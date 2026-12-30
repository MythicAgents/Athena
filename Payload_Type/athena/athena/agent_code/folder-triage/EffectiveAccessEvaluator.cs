using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace folder_triage
{
    internal interface IAccessEvaluator
    {
        AccessRights EvaluateDirectory(string path);
        AccessRights EvaluateFile(FileInfo fileInfo);
    }

    [SupportedOSPlatform("windows")]
    internal sealed class EffectiveAccessEvaluator : IAccessEvaluator
    {
        private const int GenericReadMask = unchecked((int)0x80000000);
        private const int GenericWriteMask = 0x40000000;
        private const int GenericExecuteMask = 0x20000000;
        private const int GenericAllMask = 0x10000000;

        private const int ReadBits = (int)(FileSystemRights.ReadData | FileSystemRights.Read);
        private const int WriteBits = (int)(FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Write);
        private const int ModifyOnlyBits = (int)(
            FileSystemRights.Delete |
            FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership);

        private readonly HashSet<SecurityIdentifier> _identitySids;

        public EffectiveAccessEvaluator()
        {
            _identitySids = CaptureCurrentIdentitySids();
        }

        public AccessRights EvaluateDirectory(string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            if (!ProbeDirectoryRead(path, out bool probeReadable))
            {
                return new AccessRights(false, false, false);
            }

            AccessRights? dacl = TryReadDirectoryDacl(path);
            return dacl is null
                ? new AccessRights(probeReadable, false, false)
                : dacl.Value with { CanRead = probeReadable };
        }

        public AccessRights EvaluateFile(FileInfo fileInfo)
        {
            ArgumentNullException.ThrowIfNull(fileInfo);
            if (!ProbeFileRead(fileInfo.FullName, out bool probeReadable))
            {
                return new AccessRights(false, false, false);
            }

            AccessRights? dacl = TryReadFileDacl(fileInfo);
            if (dacl is null)
            {
                return new AccessRights(probeReadable, false, false);
            }

            bool canWrite = dacl.Value.CanWrite && !fileInfo.IsReadOnly;
            return new AccessRights(probeReadable, canWrite, dacl.Value.CanModify);
        }

        internal static AccessRights EvaluateRules(
            AuthorizationRuleCollection rules,
            IReadOnlySet<SecurityIdentifier> identitySids)
        {
            ArgumentNullException.ThrowIfNull(rules);
            ArgumentNullException.ThrowIfNull(identitySids);

            int explicitAllowed = 0;
            int explicitDenied = 0;
            int inheritedAllowed = 0;
            int inheritedDenied = 0;
            foreach (AuthorizationRule rawRule in rules)
            {
                if (rawRule is not FileSystemAccessRule ace || !MatchesIdentity(ace, identitySids))
                {
                    continue;
                }

                if ((ace.PropagationFlags & PropagationFlags.InheritOnly) != 0)
                {
                    continue;
                }

                int mask = NormalizeGenericMask((int)ace.FileSystemRights);
                bool isDeny = ace.AccessControlType == AccessControlType.Deny;
                if (ace.IsInherited)
                {
                    if (isDeny)
                    {
                        inheritedDenied |= mask;
                    }
                    else
                    {
                        inheritedAllowed |= mask;
                    }
                }
                else
                {
                    if (isDeny)
                    {
                        explicitDenied |= mask;
                    }
                    else
                    {
                        explicitAllowed |= mask;
                    }
                }
            }

            // Windows canonical DACL precedence: explicit ACEs override inherited ACEs.
            int effective = (explicitAllowed & ~explicitDenied)
                | (inheritedAllowed & ~inheritedDenied & ~explicitDenied & ~explicitAllowed);
            bool canModify = (effective & ModifyOnlyBits) != 0
                || (effective & (int)FileSystemRights.Modify) == (int)FileSystemRights.Modify
                || (effective & (int)FileSystemRights.FullControl) == (int)FileSystemRights.FullControl;
            return new AccessRights(
                (effective & ReadBits) != 0,
                (effective & WriteBits) != 0,
                canModify);
        }

        internal static int NormalizeGenericMask(int rawMask)
        {
            int normalized = rawMask;
            if ((rawMask & GenericAllMask) != 0)
            {
                normalized |= (int)FileSystemRights.FullControl;
            }

            if ((rawMask & GenericReadMask) != 0)
            {
                normalized |= (int)FileSystemRights.Read;
            }

            if ((rawMask & GenericWriteMask) != 0)
            {
                normalized |= (int)FileSystemRights.Write;
            }

            if ((rawMask & GenericExecuteMask) != 0)
            {
                normalized |= (int)FileSystemRights.ExecuteFile;
            }

            return normalized;
        }

        private AccessRights? TryReadDirectoryDacl(string path)
        {
            try
            {
                DirectorySecurity security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
                AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                return EvaluateRules(rules, _identitySids);
            }
            catch (Exception ex) when (IsAclUnavailable(ex))
            {
                return null;
            }
        }

        private AccessRights? TryReadFileDacl(FileInfo fileInfo)
        {
            try
            {
                FileSecurity security = fileInfo.GetAccessControl(AccessControlSections.Access);
                AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                return EvaluateRules(rules, _identitySids);
            }
            catch (Exception ex) when (IsAclUnavailable(ex))
            {
                return null;
            }
        }

        private static bool ProbeDirectoryRead(string path, out bool readable)
        {
            try
            {
                using IEnumerator<string> enumerator = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
                _ = enumerator.MoveNext();
                readable = true;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                readable = false;
                return true;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or IOException)
            {
                readable = false;
                return false;
            }
        }

        private static bool ProbeFileRead(string path, out bool readable)
        {
            try
            {
                using FileStream _ = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                readable = true;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                readable = false;
                return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                readable = false;
                return false;
            }
        }

        private static bool MatchesIdentity(FileSystemAccessRule ace, IReadOnlySet<SecurityIdentifier> identitySids)
        {
            try
            {
                SecurityIdentifier sid = ace.IdentityReference as SecurityIdentifier
                    ?? (SecurityIdentifier)ace.IdentityReference.Translate(typeof(SecurityIdentifier));
                return identitySids.Contains(sid);
            }
            catch (IdentityNotMappedException)
            {
                return false;
            }
        }

        private static HashSet<SecurityIdentifier> CaptureCurrentIdentitySids()
        {
            var sids = new HashSet<SecurityIdentifier>();
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User is not null)
            {
                sids.Add(identity.User);
            }

            if (identity.Groups is null)
            {
                return sids;
            }

            foreach (IdentityReference group in identity.Groups)
            {
                if (group is SecurityIdentifier sid)
                {
                    sids.Add(sid);
                }
            }

            return sids;
        }

        private static bool IsAclUnavailable(Exception ex)
        {
            return ex is UnauthorizedAccessException or PrivilegeNotHeldException or IOException or PlatformNotSupportedException;
        }
    }
}
