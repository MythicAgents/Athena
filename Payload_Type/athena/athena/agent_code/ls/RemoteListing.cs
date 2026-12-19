

using Agent.Models;

namespace Agent
{
    internal class RemoteListing
    {
        internal static FileBrowserTaskResponse GetRemoteListing(string path, string host, string task_id)
        {
            try
            {
                UNCPathParser parser = new UNCPathParser(path);
                if (Directory.Exists(parser.FullPath))
                {
                    return GetRemoteDirectory(parser, task_id, host);
                }

                if (File.Exists(parser.FullPath))
                {
                    return GetRemoteSingleFile(parser, host, task_id);
                }

                return new FileBrowserTaskResponse()
                {
                    user_output = "Path doesn't exist!",
                    status = "error",
                    completed = true,
                    task_id = task_id
                };
            }
            catch (Exception e)
            {
                return new FileBrowserTaskResponse()
                {
                    task_id = task_id,
                    user_output = e.ToString(),
                    status = "error",
                    completed = true,
                };
            }
        }
        internal static FileBrowserTaskResponse GetRemoteSingleFile(UNCPathParser parser, string host, string task_id)
        {
            FileInfo file = new FileInfo(parser.FullPath);
            var result = new FileBrowserTaskResponse()
            {
                task_id = task_id,
                completed = true,
                file_browser = new FileBrowser
                {
                    host = host,
                    is_file = true,
                    permissions = new Dictionary<string, string>(),
                    name = parser.GetFileName(),
                    parent_path = parser.GetParentPath(false),
                    success = true,
                    update_deleted = false,
                    access_time = LsUtilities.GetTimeStamp(new DateTimeOffset(file.LastAccessTime).ToUnixTimeMilliseconds()),
                    modify_time = LsUtilities.GetTimeStamp(new DateTimeOffset(file.LastWriteTime).ToUnixTimeMilliseconds()),
                    size = file.Exists ? file.Length : 0,
                    files = new List<FileBrowserFile>(),
                },
            };

            if (file.Exists)
            {
                result.user_output = "Done, data sent to file browser.";
            }
            else
            {
                result.user_output = "No files returned.";
            }

            return result;
        }

        internal static FileBrowserTaskResponse GetRemoteDirectory(UNCPathParser parser, string task_id, string host)
        {
            DirectoryInfo file = new DirectoryInfo(parser.FullPath);
            var files = LsUtilities.GetFiles(parser.FullPath).ToList<FileBrowserFile>();
            var result = new FileBrowserTaskResponse()
            {
                task_id = task_id,
                completed = true,
                file_browser = new FileBrowser
                {
                    host = host,
                    is_file = false,
                    permissions = new Dictionary<string, string>(),
                    name = parser.GetFileName(),
                    parent_path = parser.GetParentPath(false),
                    update_deleted = true,
                    success = true,
                    access_time = LsUtilities.GetTimeStamp(new DateTimeOffset(file.LastAccessTime).ToUnixTimeMilliseconds()),
                    modify_time = LsUtilities.GetTimeStamp(new DateTimeOffset(file.LastWriteTime).ToUnixTimeMilliseconds()),
                    size = 0,
                    files = files,
                },
            };

            result.user_output = $"Returned {files.Count} files in File Browser";

            return result;
        }
    }
}
