using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace folder_triage
{
    internal sealed class CertInspector
    {
        private const long MaxPemInspectBytes = 4 * 1024 * 1024;
        private const string PemHeaderPrefix = "-----BEGIN ";
        private const string PrivateKeyMarker = "PRIVATE KEY";
        private const string BasicConstraintsOid = "2.5.29.19";
        private const string SubjectAltNameOid = "2.5.29.17";

        private static readonly Regex CertBlockRegex = new(
            @"-----BEGIN (?:TRUSTED |X509 )?CERTIFICATE-----[\s\S]+?-----END (?:TRUSTED |X509 )?CERTIFICATE-----",
            RegexOptions.Compiled,
            ClassifierRule.DefaultRegexTimeout);

        private static readonly Regex KeyBlockRegex = new(
            @"-----BEGIN [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----[\s\S]+?-----END [A-Z0-9 ]*PRIVATE KEY(?: BLOCK)?-----",
            RegexOptions.Compiled,
            ClassifierRule.DefaultRegexTimeout);

        private static readonly Regex EncryptedPemRegex = new(
            @"-----BEGIN [A-Z0-9 ]*ENCRYPTED[A-Z0-9 ]*PRIVATE KEY-----|Proc-Type:\s*4,\s*ENCRYPTED",
            RegexOptions.Compiled,
            ClassifierRule.DefaultRegexTimeout);

        private readonly IReadOnlyList<string> _defaultPasswords;

        public CertInspector(IReadOnlyList<string>? defaultPasswords = null)
        {
            _defaultPasswords = defaultPasswords ?? [];
        }

        public IReadOnlyList<string> Inspect(FileInfo fileInfo, string? alternativePath = null)
        {
            ArgumentNullException.ThrowIfNull(fileInfo);
            string rawName = alternativePath is null ? fileInfo.Name : Path.GetFileName(alternativePath);
            string displayName = RuleMatcher.UnwrapBackupFileName(rawName);
            var reasons = new List<string>();
            bool noPasswordRequired;

            string? pemText = TryReadPemContent(fileInfo);
            using X509Certificate2? cert = pemText is not null
                ? InspectPem(pemText, displayName, reasons, out noPasswordRequired)
                : InspectBinary(fileInfo.FullName, displayName, reasons, out noPasswordRequired);

            if (cert is not null && cert.HasPrivateKey)
            {
                AppendPrivateKeyDetails(cert, noPasswordRequired, reasons);
            }

            return reasons;
        }

        private static string? TryReadPemContent(FileInfo fileInfo)
        {
            if (!fileInfo.Exists || fileInfo.Length == 0 || fileInfo.Length > MaxPemInspectBytes)
            {
                return null;
            }

            string? text = TryReadText(fileInfo.FullName);
            if (text is null || !text.Contains(PemHeaderPrefix, StringComparison.Ordinal))
            {
                return null;
            }

            return text;
        }

        private X509Certificate2? InspectPem(
            string pemText,
            string displayName,
            List<string> reasons,
            out bool noPasswordRequired)
        {
            noPasswordRequired = false;
            if (!pemText.Contains(PrivateKeyMarker, StringComparison.Ordinal))
            {
                return null;
            }

            List<string> certBlocks = ExtractBlocks(CertBlockRegex, pemText);
            List<string> keyBlocks = ExtractBlocks(KeyBlockRegex, pemText);
            bool isEncrypted = EncryptedPemRegex.IsMatch(pemText);

            if (certBlocks.Count == 0)
            {
                InspectStandalonePemKey(keyBlocks, isEncrypted, displayName, reasons);
                return null;
            }

            if (isEncrypted)
            {
                return TryCrackPasswords(displayName, reasons, pw => LoadEncryptedPemFromBlocks(certBlocks, keyBlocks, pemText, pw));
            }

            X509Certificate2? paired = TryPairUnencryptedPem(certBlocks, keyBlocks, pemText, out noPasswordRequired);
            if (paired is not null)
            {
                return paired;
            }

            reasons.Add("HasPrivateKey");
            reasons.Add("NoPasswordRequired");
            return null;
        }

        private void InspectStandalonePemKey(
            IReadOnlyList<string> keyBlocks,
            bool isEncrypted,
            string displayName,
            List<string> reasons)
        {
            reasons.Add("HasPrivateKey");
            if (!isEncrypted)
            {
                reasons.Add("NoPasswordRequired");
                return;
            }

            TryCrackStandaloneEncryptedKey(keyBlocks, displayName, reasons);
        }

        private void TryCrackStandaloneEncryptedKey(
            IReadOnlyList<string> keyBlocks,
            string displayName,
            List<string> reasons)
        {
            foreach (string password in BuildPasswordCandidates(displayName))
            {
                if (TryDecryptAnyKeyBlock(keyBlocks, password))
                {
                    reasons.Add(password.Length == 0 ? "PasswordBlank" : $"PasswordCracked: {password}");
                    return;
                }
            }

            reasons.Add("HasPassword");
            reasons.Add("LookNearbyFor.txtFiles");
        }

        private static bool TryDecryptAnyKeyBlock(IReadOnlyList<string> keyBlocks, string password)
        {
            foreach (string keyBlock in keyBlocks)
            {
                if (TryImportEncryptedKey(keyBlock, password))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryImportEncryptedKey(string keyBlock, string password)
        {
            try
            {
                using var rsa = RSA.Create();
                rsa.ImportFromEncryptedPem(keyBlock, password);
                return true;
            }
            catch (CryptographicException)
            {
            }

            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromEncryptedPem(keyBlock, password);
                return true;
            }
            catch (CryptographicException)
            {
            }

            try
            {
                using var dsa = DSA.Create();
                dsa.ImportFromEncryptedPem(keyBlock, password);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }

        private static List<string> ExtractBlocks(Regex regex, string input)
        {
            var blocks = new List<string>();
            try
            {
                foreach (Match match in regex.Matches(input))
                {
                    blocks.Add(match.Value);
                }
            }
            catch (RegexMatchTimeoutException)
            {
            }

            return blocks;
        }

        private static string? TryReadText(string certPath)
        {
            try
            {
                return RuleMatcher.ReadFileTextShared(certPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static X509Certificate2? TryPairUnencryptedPem(
            IReadOnlyList<string> certBlocks,
            IReadOnlyList<string> keyBlocks,
            string fallbackPem,
            out bool noPasswordRequired)
        {
            noPasswordRequired = false;
            IReadOnlyList<string> keys = keyBlocks.Count > 0 ? keyBlocks : [fallbackPem];
            foreach (string keyPem in keys)
            {
                X509Certificate2? match = TryPairKeyWithCerts(certBlocks, keyPem, pw: null);
                if (match is not null)
                {
                    noPasswordRequired = true;
                    return match;
                }
            }

            return null;
        }

        private static X509Certificate2 LoadEncryptedPemFromBlocks(
            IReadOnlyList<string> certBlocks,
            IReadOnlyList<string> keyBlocks,
            string fallbackPem,
            string password)
        {
            IReadOnlyList<string> keys = keyBlocks.Count > 0 ? keyBlocks : [fallbackPem];
            foreach (string keyPem in keys)
            {
                X509Certificate2? match = TryPairKeyWithCerts(certBlocks, keyPem, password);
                if (match is not null)
                {
                    return match;
                }
            }

            throw new CryptographicException("No matching certificate and encrypted private key pair found.");
        }

        private static X509Certificate2? TryPairKeyWithCerts(
            IReadOnlyList<string> certBlocks,
            string keyPem,
            string? pw)
        {
            foreach (string certPem in certBlocks)
            {
                try
                {
                    X509Certificate2 candidate = pw is null
                        ? X509Certificate2.CreateFromPem(certPem, keyPem)
                        : X509Certificate2.CreateFromEncryptedPem(certPem, keyPem, pw);
                    if (candidate.HasPrivateKey)
                    {
                        return candidate;
                    }

                    candidate.Dispose();
                }
                catch (CryptographicException)
                {
                }
            }

            return null;
        }

        private X509Certificate2? InspectBinary(
            string certPath,
            string displayName,
            List<string> reasons,
            out bool noPasswordRequired)
        {
            noPasswordRequired = false;
            X509ContentType? contentType = TryGetContentType(certPath);
            if (contentType is null || contentType == X509ContentType.Unknown)
            {
                return null;
            }

            if (contentType == X509ContentType.Pkcs12)
            {
                return TryLoadPkcs12OrCrack(certPath, displayName, reasons, out noPasswordRequired);
            }

            return TryLoadPublicCert(certPath);
        }

        private static X509ContentType? TryGetContentType(string certPath)
        {
            try
            {
                return X509Certificate2.GetCertContentType(certPath);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private X509Certificate2? TryLoadPkcs12OrCrack(
            string certPath,
            string displayName,
            List<string> reasons,
            out bool noPasswordRequired)
        {
            noPasswordRequired = false;
            try
            {
                X509Certificate2 loaded = X509CertificateLoader.LoadPkcs12FromFile(certPath, null, X509KeyStorageFlags.EphemeralKeySet);
                noPasswordRequired = true;
                return loaded;
            }
            catch (CryptographicException)
            {
                return TryCrackPasswords(
                    displayName,
                    reasons,
                    pw => X509CertificateLoader.LoadPkcs12FromFile(certPath, pw, X509KeyStorageFlags.EphemeralKeySet));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static X509Certificate2? TryLoadPublicCert(string certPath)
        {
            try
            {
                return X509CertificateLoader.LoadCertificateFromFile(certPath);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private List<string> BuildPasswordCandidates(string fileName)
        {
            var candidates = new List<string>(_defaultPasswords.Count + 1);
            candidates.AddRange(_defaultPasswords);
            candidates.Add(Path.GetFileNameWithoutExtension(fileName));
            return candidates;
        }

        private X509Certificate2? TryCrackPasswords(
            string fileName,
            List<string> reasons,
            Func<string, X509Certificate2> loader)
        {
            foreach (string password in BuildPasswordCandidates(fileName))
            {
                if (TryLoadWithPassword(loader, password, out X509Certificate2? candidate))
                {
                    reasons.Add(password.Length == 0 ? "PasswordBlank" : $"PasswordCracked: {password}");
                    return candidate;
                }
            }

            reasons.Add("HasPassword");
            reasons.Add("LookNearbyFor.txtFiles");
            return null;
        }

        private static bool TryLoadWithPassword(
            Func<string, X509Certificate2> loader,
            string password,
            out X509Certificate2? cert)
        {
            try
            {
                cert = loader(password);
                return true;
            }
            catch (CryptographicException)
            {
                cert = null;
                return false;
            }
        }

        private static void AppendPrivateKeyDetails(X509Certificate2 cert, bool noPasswordRequired, List<string> reasons)
        {
            reasons.Add("HasPrivateKey");
            if (noPasswordRequired)
            {
                reasons.Add("NoPasswordRequired");
            }

            reasons.Add($"Subject:{cert.Subject}");
            foreach (X509Extension extension in cert.Extensions)
            {
                AppendExtensionDetail(extension, reasons);
            }

            reasons.Add($"Expiry:{cert.GetExpirationDateString()}");
            reasons.Add($"Issuer:{cert.Issuer}");
        }

        private static void AppendExtensionDetail(X509Extension extension, List<string> reasons)
        {
            var asn = new AsnEncodedData(extension.Oid, extension.RawData);
            string formatted = asn.Format(false);
            string? oid = extension.Oid?.Value;

            if (oid == BasicConstraintsOid && formatted.Contains("Subject Type=CA", StringComparison.Ordinal))
            {
                reasons.Add("IsCACert");
            }
            else if (extension is X509KeyUsageExtension keyUsage)
            {
                reasons.Add(keyUsage.KeyUsages.ToString());
            }
            else if (extension is X509EnhancedKeyUsageExtension eku)
            {
                reasons.Add(string.Join('|', eku.EnhancedKeyUsages.Cast<Oid>().Select(o => o.FriendlyName ?? o.Value)));
            }
            else if (oid == SubjectAltNameOid)
            {
                reasons.Add(formatted);
            }
        }
    }
}
