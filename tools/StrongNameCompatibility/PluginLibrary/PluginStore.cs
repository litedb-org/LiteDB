using System.Linq;
using LiteDB;

namespace PluginLibrary
{
    /// <summary>Stands for a NuGet package that was compiled against LiteDB 5.0.21 and never rebuilt.</summary>
    public sealed class PluginStore
    {
        private readonly ILiteCollection<Job> _jobs;

        public PluginStore(LiteDatabase database)
        {
            _jobs = database.GetCollection<Job>("jobs");
            _jobs.EnsureIndex(x => x.Name);
        }

        public int Add(string name) => _jobs.Insert(new Job { Name = name }).AsInt32;

        public string[] FindByName(string name) =>
            _jobs.Find(x => x.Name == name).Select(x => x.Name).ToArray();

        public static string[] CompiledAgainst() => typeof(PluginStore).Assembly.GetReferencedAssemblies()
            .Where(x => x.Name == "LiteDB").Select(x => x.FullName).ToArray();
    }

    public sealed class Job
    {
        public int Id { get; set; }
        public string Name { get; set; }
    }
}
