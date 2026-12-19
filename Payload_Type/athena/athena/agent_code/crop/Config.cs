using System;
using System.Collections.Generic;

namespace Agent
{
    internal sealed class Config
    {
        public string TargetPath { get; init; } = string.Empty;
        public string TargetIcon { get; init; } = string.Empty;
        public string TargetFilename { get; init; } = string.Empty;
        public string TargetLocation { get; init; } = string.Empty;
        public string TaskId { get; init; } = string.Empty;

        public static bool TryWalkDirectoryTree(
            string root,
            out List<string> folders,
            Action<string, string>? onDirectoryError = null)
        {
            folders = new List<string>();
            if (!Directory.Exists(root))
            {
                return false;
            }

            Stack<string> dirs = new Stack<string>();
            dirs.Push(root);
            folders.Add(root);

            while (dirs.Count > 0)
            {
                string currentDir = dirs.Pop();
                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(currentDir);
                }
                catch (UnauthorizedAccessException e)
                {
                    onDirectoryError?.Invoke(currentDir, e.Message);
                    continue;
                }
                catch (DirectoryNotFoundException e)
                {
                    onDirectoryError?.Invoke(currentDir, e.Message);
                    continue;
                }

                foreach (string str in subDirs)
                {
                    dirs.Push(str);
                    folders.Add(str);
                }
            }

            return true;
        }
    }
}
