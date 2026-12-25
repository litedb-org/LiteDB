using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// `var db = new LiteDatabase(file);` followed by `BsonMapper.Global...`, as applications written for
    /// 5.0.21 do. Every expected document is what 5.0.21 stores for the same code; v6 first ignored the
    /// configuration, because each database opened without a mapper used a copy of Global.
    /// </summary>
    [Collection(GlobalMapperCollection.Name)]
    public class LateGlobalMapper_Tests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Late_RegisterType_stores_and_reads_through_the_converter(bool existing)
        {
            var stored = new BsonDocument { ["_id"] = 1, ["Password"] = "ENC(secret)" };
            WithLateConfiguration(existing, "logins", stored,
                global => global.RegisterType<Encrypted>(x => "ENC(" + x.Value + ")",
                    bson => new Encrypted { Value = bson.AsString.Substring(4).TrimEnd(')') }),
                db =>
                {
                    var logins = db.GetCollection<Login>("logins");
                    if (!existing) logins.Insert(new Login { Id = 1, Password = new Encrypted { Value = "secret" } });
                    logins.FindById(1).Password.Value.Should().Be("secret");
                    logins.Insert(new Login { Id = 2, Password = new Encrypted { Value = "other" } });
                    db.GetCollection("logins").FindById(2)["Password"].AsString.Should().Be("ENC(other)");
                });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Late_ResolveCollectionName_selects_the_collection(bool existing)
        {
            WithLateConfiguration(existing, "my_User", new BsonDocument { ["_id"] = 1, ["Name"] = "Ann" },
                global => global.ResolveCollectionName = type => "my_" + type.Name,
                db =>
                {
                    var users = db.GetCollection<User>();
                    if (!existing) users.Insert(new User { Id = 1, Name = "Ann" });
                    users.Count().Should().Be(1);
                    db.GetCollectionNames().Should().Equal("my_User");
                });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Late_DbRef_stores_a_reference(bool existing)
        {
            var reference = new BsonDocument { ["$id"] = 1, ["$ref"] = "users" };
            WithLateConfiguration(existing, "articles", new BsonDocument { ["_id"] = 1, ["Author"] = reference, ["Title"] = "t" },
                global => global.Entity<Article>().DbRef(x => x.Author, "users"),
                db =>
                {
                    var author = new User { Id = 1, Name = "Ann" };
                    db.GetCollection<User>("users").Insert(author);
                    var articles = db.GetCollection<Article>("articles");
                    if (!existing) articles.Insert(new Article { Id = 1, Author = author, Title = "t" });
                    articles.Insert(new Article { Id = 2, Author = author, Title = "u" });
                    db.GetCollection("articles").FindById(2)["Author"].ToString().Should().Be(reference.ToString());
                    articles.Include(x => x.Author).FindById(1).Author.Name.Should().Be("Ann");
                    articles.Count(x => x.Author.Id == 1).Should().Be(2);
                });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Late_Id_mapping_selects_the_primary_key(bool existing)
        {
            WithLateConfiguration(existing, "avatars", new BsonDocument { ["_id"] = "j1", ["Url"] = "u" },
                global => global.Entity<Avatar>().Id(x => x.Jid),
                db =>
                {
                    var avatars = db.GetCollection<Avatar>("avatars");
                    if (!existing) avatars.Insert(new Avatar { Jid = "j1", Url = "u" });
                    avatars.Insert(new Avatar { Jid = "j2", Url = "v" });
                    avatars.FindById("j1").Url.Should().Be("u");
                    avatars.FindById("j2").Url.Should().Be("v");
                });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Late_EmptyStringToNull_keeps_empty_strings(bool existing)
        {
            WithLateConfiguration(existing, "users", new BsonDocument { ["_id"] = 1, ["Name"] = "" },
                global => global.EmptyStringToNull = false,
                db =>
                {
                    var users = db.GetCollection<User>("users");
                    if (!existing) users.Insert(new User { Id = 1, Name = "" });
                    users.Insert(new User { Id = 2, Name = "" });
                    users.FindAll().Select(x => x.Name).Should().Equal("", "");
                    db.GetCollection("users").FindById(2)["Name"].IsNull.Should().BeFalse();
                });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Late_UseCamelCase_names_the_fields(bool existing)
        {
            WithLateConfiguration(existing, "users", new BsonDocument { ["_id"] = 1, ["name"] = "Ann" },
                global => global.UseCamelCase(),
                db =>
                {
                    var users = db.GetCollection<User>("users");
                    if (!existing) users.Insert(new User { Id = 1, Name = "Ann" });
                    users.Count(x => x.Name == "Ann").Should().Be(1);
                });
        }

        [Fact]
        public void A_change_after_the_first_query_reaches_documents_and_LINQ()
        {
            WithGlobal(global =>
            {
                using var db = new LiteDatabase(":memory:");
                var users = db.GetCollection<User>("users");
                users.Insert(new User { Id = 1, Name = "Ann" });
                users.Count(x => x.Name == "Ann").Should().Be(1);

                global.Entity<User>().Field(x => x.Name, "n");
                users.Insert(new User { Id = 2, Name = "Ann" });

                db.GetCollection("users").FindById(2)["n"].AsString.Should().Be("Ann");
                users.Find(x => x.Name == "Ann").Select(x => x.Id).Should().Equal(2);
            });
        }

        [Fact]
        public void Every_database_without_a_mapper_uses_Global_itself()
        {
            WithGlobal(global =>
            {
                using var first = new LiteDatabase(":memory:");
                first.Mapper.Should().BeSameAs(global);
                // Configuration through the first database is still there when the next one opens.
                first.Mapper.Entity<User>().Field(x => x.Name, "n");

                using var second = new LiteDatabase(":memory:");
                using var repository = new LiteRepository(":memory:");
                second.Mapper.Should().BeSameAs(global);
                repository.Database.Mapper.Should().BeSameAs(global);
                second.Mapper.ToDocument(new User { Id = 1, Name = "Ann" })["n"].AsString.Should().Be("Ann");
            });
        }

        [Fact]
        public void A_database_with_its_own_mapper_is_not_reached_by_Global_and_does_not_reach_it()
        {
            WithGlobal(global =>
            {
                var own = new BsonMapper();
                using var isolated = new LiteDatabase(":memory:", own);
                using var shared = new LiteDatabase(":memory:");
                global.Entity<User>().Field(x => x.Name, "global_name");
                own.Entity<User>().Field(x => x.Name, "own_name");
                own.EmptyStringToNull = false;

                foreach (var (db, field) in new[] { (isolated, "own_name"), (shared, "global_name") })
                {
                    var users = db.GetCollection<User>("users");
                    users.Insert(new User { Id = 1, Name = "Ann" });
                    db.GetCollection("users").FindById(1)[field].AsString.Should().Be("Ann");
                    users.Count(x => x.Name == "Ann").Should().Be(1);
                }
                global.EmptyStringToNull.Should().BeTrue();
            });
        }

        [Fact]
        public void Databases_map_new_types_while_another_thread_configures_others()
        {
            for (var round = 0; round < 20; round++)
            {
                WithGlobal(global =>
                {
                    var stop = false;
                    var configure = Task.Run(() =>
                    {
                        while (!Volatile.Read(ref stop))
                        {
                            global.RegisterType<Encrypted>(x => x.Value, bson => new Encrypted { Value = bson.AsString });
                            global.Entity<Avatar>().Id(x => x.Jid);
                        }
                    });
                    try
                    {
                        // Every database races the first mapping of User and Article in the shared mapper.
                        Parallel.For(0, 8, id =>
                        {
                            using var db = new LiteDatabase(":memory:");
                            var articles = db.GetCollection<Article>("articles");
                            articles.Insert(new Article { Id = id + 1, Title = "t" + id, Author = new User { Id = id, Name = "a" + id } });
                            articles.FindOne(x => x.Title == "t" + id && x.Author.Name == "a" + id).Id.Should().Be(id + 1);
                            db.GetCollection("articles").FindAll().Single()["_id"].AsInt32.Should().Be(id + 1);
                        });
                    }
                    finally
                    {
                        Volatile.Write(ref stop, true);
                        configure.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    }
                });
            }
        }

        /// <summary>
        /// Open without a mapper, configure Global, then run <paramref name="use"/>. An existing file
        /// already holds <paramref name="stored"/>, which a new file must hold afterwards.
        /// </summary>
        private static void WithLateConfiguration(bool existing, string collection, BsonDocument stored,
            Action<BsonMapper> configure, Action<LiteDatabase> use)
        {
            WithGlobal(global =>
            {
                using var file = new TempFile();
                if (existing)
                {
                    using var writer = new LiteDatabase(file.Filename, new BsonMapper());
                    writer.GetCollection(collection).Insert(new BsonDocument(stored));
                }

                using (var db = new LiteDatabase(file.Filename))
                {
                    configure(global);
                    use(db);
                }

                using var reopened = new LiteDatabase(file.Filename, new BsonMapper());
                reopened.GetCollection(collection).FindById(stored["_id"]).ToString().Should().Be(stored.ToString());
            });
        }

        private static void WithGlobal(Action<BsonMapper> test)
        {
            var original = BsonMapper.Global;
            var global = BsonMapper.Global = new BsonMapper();
            try { test(global); }
            finally { BsonMapper.Global = original; }
        }

        public class User
        {
            public int Id { get; set; }
            public string Name { get; set; }
        }

        public class Article
        {
            public int Id { get; set; }
            public User Author { get; set; }
            public string Title { get; set; }
        }

        public class Encrypted
        {
            public string Value { get; set; }
        }

        public class Login
        {
            public int Id { get; set; }
            public Encrypted Password { get; set; }
        }

        public class Avatar
        {
            public string Jid { get; set; }
            public string Url { get; set; }
        }
    }
}
