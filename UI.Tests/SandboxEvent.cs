using ApiSandbox;
using RaceLib;
using System;
using System.IO;
using Timing;
using Tools;
using Xunit;

namespace UI.Tests
{
    // The database factory and settings are process-wide.
    [CollectionDefinition("Sandbox", DisableParallelization = true)]
    public class SandboxCollection { }

    internal sealed class SandboxEvent : IDisposable
    {
        private readonly DirectoryInfo data = Directory.CreateTempSubdirectory("ft-test-");
        private readonly DirectoryInfo previous = IOTools.WorkingDirectory;
        public EventManager Manager { get; }
        public string Root { get; }

        public SandboxEvent()
        {
            IOTools.WorkingDirectory = data;
            Logger.Init(data.CreateSubdirectory("log"));
            var events = data.CreateSubdirectory("events");
            DatabaseFactory.Init(new DB.DatabaseFactory(data, events));
            var profile = new Profile(data, "Sandbox");
            TimingSystemSettings.Write(profile, new TimingSystemSettings[] {
                new DummySettings { Role = TimingSystemRole.Primary, GenerateRandomLaps = false }
            });
            Guid id = DemoEvent.FindOrCreate(events);
            Root = Path.Combine(events.FullName, id.ToString());
            Manager = new EventManager(profile);
            DemoEvent.Load(Manager, id);
            DemoEvent.FillIfEmpty(Manager);
        }

        public void Dispose()
        {
            Manager.Dispose();
            Logger.CleanUp();
            IOTools.WorkingDirectory = previous;
            data.Delete(true);
        }
    }
}
