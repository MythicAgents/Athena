
using Agent.Models;
using System.Net;

namespace Agent
{
    internal class LocalListing
    {
        internal static FileBrowserTaskResponse GetLocalListing(string path, string task_id)
        {
            if (path == "." || string.IsNullOrEmpty(path))
            {
                path = Directory.GetCurrentDirectory();
            }

            try
            {
                if (Directory.Exists(path))
                {
                    return GetLocalDirectoryListing(path, task_id);
                }

                if (File.Exists(path))
                {
                    return GetSingleFileLocalListingResult(path, task_id);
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

        internal static FileBrowserTaskResponse GetSingleFileLocalListingResult(string path, string task_id)
        {
            FileInfo file = new FileInfo(path);
            var result = new FileBrowserTaskResponse()
            {
                task_id = task_id,
                completed = true,
                file_browser = new FileBrowser
                {
                    host = Dns.GetHostName(),
                    is_file = true,
                    permissions = new Dictionary<string, string>(),
                    name = file.Name,
                    parent_path = LsUtilities.FormatDirectoryPath(file.Directory),
                    success = true,
                    update_deleted = false,
                    access_time = LsUtilities.GetTimeStamp(new DateTimeOffset(file.LastAccessTime).ToUnixTimeMilliseconds()),
                    modify_time = LsUtilities.GetTimeStamp(new DateTimeOffset(file.LastWriteTime).ToUnixTimeMilliseconds()),
                    size = file.Exists ? file.Length : 0,
                    files = new List<FileBrowserFile>(),
                },
            };

            if(file.Exists)
            {
                result.user_output = "Done, data sent to file browser.";
            }
            else
            {
                result.user_output = "No files returned.";
            }

            return result;
        }

        private static FileBrowserTaskResponse GetLocalDirectoryListing(string path, string task_id)
        {
            DirectoryInfo file = new DirectoryInfo(path);
            var files = LsUtilities.GetFiles(path).ToList<FileBrowserFile>();
            var result = new FileBrowserTaskResponse()
            {
                task_id = task_id,
                completed = true,
                file_browser = new FileBrowser
                {
                    host = Dns.GetHostName(),
                    is_file = false,
                    permissions = new Dictionary<string, string>(),
                    name = file.Name,
                    parent_path = LsUtilities.GetParentDirectory(file),
                    success = true,
                    update_deleted = true,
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
