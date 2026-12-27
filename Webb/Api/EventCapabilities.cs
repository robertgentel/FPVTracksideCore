using System;
using System.Collections.Generic;
using System.IO;

namespace Webb.Api
{
    public partial class RestApi
    {
        private event Action<Dictionary<string, int>> DescribeEvent;

        private Dictionary<string, int> Capabilities(ApiRole role)
        {
            var result = new Dictionary<string, int>();
            if (role >= ApiRole.Operator && eventManager.EventId != Guid.Empty &&
                Directory.Exists(attemptDirectory?.Invoke()))
                DescribeEvent?.Invoke(result);
            return result;
        }

        // A capability check must not create directories or enrol an event.
        // The real write still checks for failures before mutating the race.
        private static bool JournalPathAvailable(string path)
        {
            var dir = new DirectoryInfo(path);
            while (!dir.Exists)
            {
                if (File.Exists(dir.FullName) || dir.Parent == null) return false;
                dir = dir.Parent;
            }
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(dir.FullName) &
                (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0)
                return false;
            return true;
        }
    }
}
