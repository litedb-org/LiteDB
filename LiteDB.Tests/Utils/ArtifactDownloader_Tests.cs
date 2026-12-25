using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests
{
    public class ArtifactDownloader_Tests : IDisposable
    {
        private const string Body = "litedb artifact fixture";
        private const string Ok = "200 OK";
        private const string Cut = "200 Cut";
        private const string Stall = "200 Stall";

        private readonly string _root = Path.Combine(Path.GetTempPath(), "litedb-download-test-" + Guid.NewGuid().ToString("n"));
        private readonly List<int> _pauses = new List<int>();
        private readonly ArtifactDownloader _downloader;

        public ArtifactDownloader_Tests()
        {
            Directory.CreateDirectory(_root);
            _downloader = new ArtifactDownloader(pause => _pauses.Add((int)Math.Round(pause.TotalSeconds)), minRetrySeconds: 1);
        }

        [Fact]
        public void Http_429_Without_Retry_After_Waits_Longer_Each_Time()
        {
            using (var server = new Listener("429 Busy", "429 Busy", "429 Busy", Ok))
            {
                this.Download(server).Should().Be(Body);
                server.Requests.Should().Be(4);
            }

            _pauses.Should().Equal(3, 9, 27);
        }

        [Theory]
        [InlineData("12", 12)]
        [InlineData("3600", 30)]
        [InlineData("0", 3)]
        [InlineData("soon", 3)]
        [InlineData("Fri, 01 Jan 2100 00:00:00 GMT", 30)]
        [InlineData("Sat, 01 Jan 2000 00:00:00 GMT", 3)]
        public void Http_429_Waits_As_Retry_After_Asks_Up_To_A_Limit(string retryAfter, int pause)
        {
            using (var server = new Listener("429 Busy\r\nRetry-After: " + retryAfter, Ok))
            {
                this.Download(server).Should().Be(Body);
            }

            _pauses.Should().Equal(pause);
        }

        [Theory]
        [InlineData("503 Unavailable")]
        [InlineData(Cut)]
        public void Http_503_Or_A_Broken_Connection_Is_Asked_Again(string failure)
        {
            using (var server = new Listener(failure, Ok))
            {
                this.Download(server).Should().Be(Body);
                server.Requests.Should().Be(2);
            }

            _pauses.Should().Equal(3);
        }

        [Fact]
        public void Http_404_Fails_At_Once()
        {
            using (var server = new Listener("404 Not Found", Ok))
            {
                Action act = () => this.Download(server);

                act.Should().Throw<IOException>().Where(x =>
                    x.Message.Contains("Attempts: HTTP 404.") && x.Message.Contains(ArtifactFixtures.DirectoryVariable));
                server.Requests.Should().Be(1);
            }

            _pauses.Should().BeEmpty();
        }

        [Fact]
        public void Wrong_Hash_Fails_At_Once_And_Caches_Nothing()
        {
            var manifest = ArtifactFixtures.ParseManifest(
                "{\"revision\":\"" + new string('a', 40) + "\",\"files\":{\"Sample.zip\":{\"path\":\"Sample.zip\",\"sha256\":\"" +
                new string('0', 64) + "\"}}}", "test-manifest.json");

            using (var server = new Listener(Ok))
            {
                Action act = () => ArtifactFixtures.Resolve(manifest, "Sample.zip", null, _root,
                    (url, target) => _downloader.Download(server.Url, target));

                act.Should().Throw<InvalidDataException>().Where(x => x.Message.Contains("hash mismatch"));
                server.Requests.Should().Be(1);
            }

            _pauses.Should().BeEmpty();
            Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Should().BeEmpty();
        }

        [Fact]
        public void Last_Failure_Names_The_Status_Of_Each_Attempt()
        {
            using (var server = new Listener("429 Busy", "503 Unavailable", "500 Error", "429 Busy", Ok))
            {
                Action act = () => this.Download(server);

                act.Should().Throw<IOException>()
                    .Where(x => x.Message.Contains("Attempts: HTTP 429; HTTP 503; HTTP 500; HTTP 429."));
                server.Requests.Should().Be(4);
            }

            _pauses.Should().Equal(3, 9, 27);
        }

        [Fact]
        public void All_Downloads_Share_One_Retry_Budget()
        {
            using (var server = new Listener("503 Unavailable\r\nRetry-After: 30"))
            {
                Action act = () => this.Download(server);

                act.Should().Throw<IOException>();
                act.Should().Throw<IOException>();
                _pauses.Sum().Should().BeLessOrEqualTo((int)ArtifactDownloader.RetryBudget.TotalSeconds);

                // With the budget used up, a download is a single attempt.
                act.Should().Throw<IOException>()
                    .Where(x => x.Message.Contains("Attempts: HTTP 503.") && x.Message.Contains("used up"));
            }
        }

        [Fact]
        public void A_Stalled_Retry_Is_Limited_When_The_Budget_Is_Used_Up()
        {
            using (var server = new Listener("429 Busy\r\nRetry-After: 60", "429 Busy\r\nRetry-After: 60", Stall))
            {
                Action act = () => this.Download(server);

                act.Should().Throw<IOException>()
                    .Where(x => x.Message.Contains("Attempts: HTTP 429; HTTP 429; no answer within 1 s.") && x.Message.Contains("used up"));
            }

            _pauses.Should().Equal(30, 30);
        }

        public void Dispose()
        {
            Directory.Delete(_root, true);
        }

        private string Download(Listener server)
        {
            var target = Path.Combine(_root, Guid.NewGuid().ToString("n"));
            _downloader.Download(server.Url, target);
            return File.ReadAllText(target);
        }

        /// <summary>
        /// Answers each connection with the next status line and headers; the last one repeats.
        /// Cut closes the connection before the announced end of the body; Stall keeps it open.
        /// </summary>
        private sealed class Listener : IDisposable
        {
            private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly string[] _answers;
            private readonly Task _loop;
            private readonly ManualResetEventSlim _stopped = new ManualResetEventSlim();
            private int _requests;

            public Listener(params string[] answers)
            {
                _answers = answers;
                _listener.Start();
                _loop = Task.Run(this.Serve);
            }

            public int Requests => _requests;

            public string Url => "http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + "/fixture";

            public void Dispose()
            {
                _stopped.Set();
                _listener.Stop();
                _loop.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }

            private void Serve()
            {
                while (true)
                {
                    try
                    {
                        using (var client = _listener.AcceptTcpClient())
                        using (var stream = client.GetStream())
                        using (var reader = new StreamReader(stream))
                        {
                            while (!string.IsNullOrEmpty(reader.ReadLine()))
                            {
                            }

                            var answer = _answers[Math.Min(_requests++, _answers.Length - 1)];
                            var length = answer == Cut || answer == Stall ? Body.Length + 1 : Body.Length;
                            var bytes = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 {answer}\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n{Body}");
                            stream.Write(bytes, 0, bytes.Length);
                            if (answer == Stall) _stopped.Wait();
                        }
                    }
                    catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
                    {
                        return; // stopped
                    }
                }
            }
        }
    }
}
