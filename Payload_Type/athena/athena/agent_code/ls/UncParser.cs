using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Agent
{
    internal class UNCPathParser
    {
        internal string FullPath { get; set; }

        internal UNCPathParser(string uncPath)
        {
            this.FullPath = (uncPath ?? string.Empty).Replace('/', '\\').TrimEnd('\\');
        }

        internal bool TryGetParentPath(out string parentPath, bool includeServer = false)
        {
            if (!IsUNCPathValid())
            {
                parentPath = string.Empty;
                return false;
            }

            int lastSeparatorIndex = FullPath.LastIndexOf('\\');
            if (lastSeparatorIndex <= 1)
            {
                parentPath = string.Empty; // No parent path, root directory
                return true;
            }

            if (includeServer)
            {
                parentPath = FullPath.Substring(0, lastSeparatorIndex + 1); // Include the separator
                return true;
            }

            int serverEndIndex = FullPath.IndexOf('\\', 2); // Start searching after the first two backslashes
            if (serverEndIndex != -1 && serverEndIndex < FullPath.Length - 1)
            {
                parentPath = FullPath.Substring(serverEndIndex + 1, lastSeparatorIndex - serverEndIndex).TrimEnd('\\');
            }
            else
            {
                parentPath = FullPath.Substring(0, lastSeparatorIndex).TrimEnd('\\');
            }

            return true;
        }

        internal string GetParentPath(bool includeServer = false)
        {
            return TryGetParentPath(out string parentPath, includeServer) ? parentPath : string.Empty;
        }

        internal bool TryGetFileName(out string fileName)
        {
            if (!IsUNCPathValid())
            {
                fileName = string.Empty;
                return false;
            }

            int lastSeparatorIndex = FullPath.LastIndexOf('\\');
            if (lastSeparatorIndex != -1 && lastSeparatorIndex < FullPath.Length - 1)
            {
                fileName = FullPath.Substring(lastSeparatorIndex + 1);
            }
            else
            {
                fileName = FullPath; // Path is the root directory itself
            }

            return true;
        }

        internal string GetFileName()
        {
            return TryGetFileName(out string fileName) ? fileName : string.Empty;
        }

        internal bool IsUNCPathValid()
        {
            // A basic check to determine if the provided path looks like a UNC path
            return FullPath.StartsWith(@"\\") && FullPath.Length > 2;
        }
    }
}
