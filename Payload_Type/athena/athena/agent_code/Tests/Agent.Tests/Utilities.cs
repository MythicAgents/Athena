using System.IO.Compression;

namespace Agent.Tests
{
    public static class Utilities
    {
        private const string AlphanumericChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

        public static string CreateTempDirectoryWithFiles(int fileCount = 6, int seed = 1337)
        {
            string tempDirectoryPath = Path.Combine(Path.GetTempPath(), "AthenaTestFiles_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDirectoryPath);

            var random = new Random(seed);
            for (int i = 0; i < fileCount; i++)
            {
                string filePath = Path.Combine(tempDirectoryPath, $"RandomFile_{i + 1}.txt");
                int contentLength = random.Next(100, 500);
                byte[] fileContent = new byte[contentLength];
                random.NextBytes(fileContent);
                File.WriteAllBytes(filePath, fileContent);
            }

            return tempDirectoryPath;
        }

        public static void CreateZipFile(string zipFilePath, int numberOfFiles = 6, int seed = 1337)
        {
            var random = new Random(seed);
            using var zipToOpen = new FileStream(zipFilePath, FileMode.Create, FileAccess.Write);
            using var archive = new ZipArchive(zipToOpen, ZipArchiveMode.Create);

            for (int i = 0; i < numberOfFiles; i++)
            {
                string fileName = $"RandomFile_{i + 1}.txt";
                int contentLength = random.Next(100, 500);
                byte[] fileContent = new byte[contentLength];
                random.NextBytes(fileContent);

                ZipArchiveEntry entry = archive.CreateEntry(fileName);
                using Stream entryStream = entry.Open();
                entryStream.Write(fileContent, 0, fileContent.Length);
            }
        }

        public static string GenerateDeterministicText(int sizeInBytes, int seed = 42)
        {
            var random = new Random(seed);
            char[] text = new char[sizeInBytes];
            for (int i = 0; i < sizeInBytes; i++)
            {
                text[i] = AlphanumericChars[random.Next(AlphanumericChars.Length)];
            }

            return new string(text);
        }

        public static void CreateTemporaryFileWithText(string filePath, int fileSizeInBytes, int seed = 42)
        {
            string text = GenerateDeterministicText(fileSizeInBytes, seed);
            File.WriteAllText(filePath, text);
        }
    }
}
