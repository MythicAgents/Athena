using Agent.Models;
using System.Collections.Concurrent;

namespace Agent
{
    internal static class LsUtilities
    {
        internal static FileBrowserFile? GetFile(string path)
        {
            FileInfo fInfo = new FileInfo(path);

            if (!fInfo.Exists)
            {
                return null;
            }

            return new FileBrowserFile
            {
                is_file = true,
                permissions = new Dictionary<string, string>(),
                name = GetFileName(path),
                access_time = GetTimeStamp(new DateTimeOffset(fInfo.LastAccessTime).ToUnixTimeMilliseconds()),
                modify_time = GetTimeStamp(new DateTimeOffset(fInfo.LastWriteTime).ToUnixTimeMilliseconds()),
                size = fInfo.Length,
            };
        }

        // This should only be hit when we actually have a directory
        internal static ConcurrentBag<FileBrowserFile> GetFiles(string path)
        {
            ConcurrentBag<FileBrowserFile> files = new ConcurrentBag<FileBrowserFile>();
            DirectoryInfo parentDirectoryInfo = new DirectoryInfo(path);
            foreach (var fInfo in parentDirectoryInfo.GetFileSystemInfos())
            {
                bool isFile = true;
                ulong accessTime = 0;
                ulong modifyTime = 0;
                long size = 0;

                try
                {
                    isFile = fInfo is not DirectoryInfo && !fInfo.Attributes.HasFlag(FileAttributes.Directory);
                }
                catch
                {
                    isFile = fInfo is not DirectoryInfo;
                }

                try
                {
                    accessTime = GetTimeStamp(new DateTimeOffset(fInfo.LastAccessTime).ToUnixTimeMilliseconds());
                    modifyTime = GetTimeStamp(new DateTimeOffset(fInfo.LastWriteTime).ToUnixTimeMilliseconds());
                }
                catch
                {
                    // Broken symlinks or restricted system files may not expose timestamps.
                }

                if (isFile && fInfo is FileInfo fileInfo)
                {
                    try
                    {
                        size = fileInfo.Length;
                    }
                    catch
                    {
                        // Broken symlinks or locked system entries (e.g. pagefile.sys) throw on Length.
                        size = 0;
                    }
                }

                files.Add(new FileBrowserFile
                {
                    is_file = isFile,
                    permissions = new Dictionary<string, string>(),
                    name = GetFileName(fInfo.FullName),
                    access_time = accessTime,
                    modify_time = modifyTime,
                    size = size,
                });
            }
            return files;
        }

        internal static string GetFileName(string path)
        {
            return System.IO.Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        }

        internal static UInt64 GetTimeStamp(long timestamp)
        {
            try
            {
                return Convert.ToUInt64(timestamp);
            }
            catch
            {
                return 0;
            }
        }

        internal static string FormatDirectoryPath(DirectoryInfo? dir)
        {
            if (dir is null)
            {
                return "";
            }

            if (OperatingSystem.IsWindows())
            {
                // Preserve Windows drive roots as "C:\\" (never "C:") so Mythic's File Browser
                // doesn't send drive-relative "C:" on subsequent clicks.
                if (dir.Parent is null &&
                    dir.FullName.Length == 3 &&
                    char.IsLetter(dir.FullName[0]) &&
                    dir.FullName[1] == ':' &&
                    dir.FullName[2] == Path.DirectorySeparatorChar)
                {
                    return dir.FullName;
                }

                return dir.FullName.TrimEnd(Path.DirectorySeparatorChar);
            }

            return dir.FullName;
        }

        internal static string GetParentDirectory(DirectoryInfo file)
        {
            return FormatDirectoryPath(file.Parent);
        }
    }
}
