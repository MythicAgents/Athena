using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace sftp
{
    internal sealed class SftpTransferOutput
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("path")]
        public string Path { get; set; } = string.Empty;

        [JsonPropertyName("file_id")]
        public string FileId { get; set; } = string.Empty;

        [JsonPropertyName("chunks")]
        public int Chunks { get; set; }

        [JsonPropertyName("completed")]
        public bool Completed { get; set; }
    }

    [JsonSourceGenerationOptions(WriteIndented = false)]
    [JsonSerializable(typeof(SftpTransferOutput))]
    internal partial class SftpJsonContext : JsonSerializerContext
    {
    }
    internal sealed record SftpFileEntry(
        string Name,
        long Size,
        DateTime LastAccessTime,
        bool IsSymbolicLink,
        bool IsDirectory,
        bool OwnerCanRead,
        bool OwnerCanWrite,
        bool OwnerCanExecute,
        bool GroupCanRead,
        bool GroupCanWrite,
        bool GroupCanExecute,
        bool OthersCanRead,
        bool OthersCanWrite,
        bool OthersCanExecute);

    internal interface ISftpSession : IDisposable
    {
        bool IsConnected { get; }
        string Host { get; }
        string Username { get; }
        string WorkingDirectory { get; }
        Task ConnectAsync(CancellationToken ct);
        IEnumerable<SftpFileEntry> ListDirectory(string path);
        void ChangeDirectory(string path);
        void CreateDirectory(string path);
        void Delete(string path);
        Stream OpenRead(string path);
        Stream OpenWrite(string path);
    }

    internal sealed class SftpClientSession : ISftpSession
    {
        private readonly SftpClient _client;
        private readonly PrivateKeyFile? _keyFile;

        public SftpClientSession(ConnectionInfo connectionInfo, PrivateKeyFile? keyFile)
        {
            _client = new SftpClient(connectionInfo);
            _keyFile = keyFile;
        }

        public bool IsConnected => _client.IsConnected;
        public string Host => _client.ConnectionInfo.Host;
        public string Username => _client.ConnectionInfo.Username;
        public string WorkingDirectory => _client.WorkingDirectory;

        public Task ConnectAsync(CancellationToken ct) => _client.ConnectAsync(ct);

        public IEnumerable<SftpFileEntry> ListDirectory(string path) =>
            _client.ListDirectory(path).Select(file => new SftpFileEntry(
                file.Name,
                file.Attributes.Size,
                file.LastAccessTime,
                file.IsSymbolicLink,
                file.IsDirectory,
                file.OwnerCanRead,
                file.OwnerCanWrite,
                file.OwnerCanExecute,
                file.GroupCanRead,
                file.GroupCanWrite,
                file.GroupCanExecute,
                file.OthersCanRead,
                file.OthersCanWrite,
                file.OthersCanExecute));

        public void ChangeDirectory(string path) => _client.ChangeDirectory(path);
        public void CreateDirectory(string path) => _client.CreateDirectory(path);
        public void Delete(string path) => _client.Delete(path);
        public Stream OpenRead(string path) => _client.OpenRead(path);
        public Stream OpenWrite(string path) => _client.OpenWrite(path);

        public void Dispose()
        {
            try
            {
                if (_client.IsConnected)
                {
                    _client.Disconnect();
                }
            }
            catch { }
            try { _client.Dispose(); } catch { }
            try { _keyFile?.Dispose(); } catch { }
        }
    }

    public class SftpFileJob
    {
        public string file_id { get; set; } = string.Empty;
        public string task_id { get; set; }
        public Stream stream { get; set; }
        public int total_chunks { get; set; }
        public int chunk_num { get; set; }
        public int chunk_size { get; set; }
        public string path { get; set; }
        public long bytesRead { get; set; }
        public bool complete { get; set; }
        public bool started { get; set; }

        public SftpFileJob(string task_id, Stream stream, string path, int chunk_size)
        {
            this.stream = stream;
            this.task_id = task_id;
            this.path = path;
            this.chunk_size = chunk_size;
            this.chunk_num = 0;
            this.total_chunks = 0;
        }

        public bool SetTotalChunks(double totalSize)
        {
            if (chunk_size <= 0 || totalSize <= 0)
            {
                return false;
            }

            try
            {
                this.total_chunks = (int)Math.Ceiling(totalSize / chunk_size);
                return this.total_chunks > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public class Plugin : IInteractivePlugin, IFilePlugin
    {
        private const int DefaultSftpPort = 22;
        private const int MinPort = 1;
        private const int MaxPort = 65535;
        private const int StatusBarWidth = 50;

        private readonly Func<ConnectionInfo, PrivateKeyFile?, ISftpSession> _sessionFactory;
        private readonly ConcurrentDictionary<string, ISftpSession> sessions = new();
        private readonly ConcurrentDictionary<string, SftpFileJob> downloadJobs = new();
        private readonly ConcurrentDictionary<string, SftpFileJob> uploadJobs = new();

        public string Name => "sftp";
        private IMessageManager messageManager { get; }
        private IAgentConfig agentConfig { get; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
            : this(messageManager, config, (ci, keyFile) => new SftpClientSession(ci, keyFile))
        {
        }

        internal Plugin(
            IMessageManager messageManager,
            IAgentConfig config,
            Func<ConnectionInfo, PrivateKeyFile?, ISftpSession> sessionFactory)
        {
            ArgumentNullException.ThrowIfNull(messageManager);
            ArgumentNullException.ThrowIfNull(config);
            ArgumentNullException.ThrowIfNull(sessionFactory);
            this.messageManager = messageManager;
            this.agentConfig = config;
            this._sessionFactory = sessionFactory;
        }

        public async Task Execute(ServerJob job)
        {
            SftpArgs? args;
            try
            {
                args = WireJson.Deserialize<SftpArgs>(job.task.parameters);
            }
            catch (Exception ex)
            {
                messageManager.WriteError(job.task.id, $"Failed to parse parameters: {ex.Message}", "invalid_arguments");
                return;
            }

            if (args is null || string.IsNullOrEmpty(args.hostname) || string.IsNullOrEmpty(args.username))
            {
                messageManager.WriteError(job.task.id, "Invalid parameters. Hostname and username are required.", "invalid_arguments");
                return;
            }

            await Connect(job.task.id, args, job.cancellationtokensource.Token);
        }

        public void Interact(InteractMessage message)
        {
            if (message.message_type == InteractiveMessageType.Exit)
            {
                Disconnect(message.task_id);
                return;
            }

            if (!sessions.TryGetValue(message.task_id, out var client) || !client.IsConnected)
            {
                ReturnOutput("Session is no longer valid. Please initiate a new session.", message.task_id);
                return;
            }

            if (string.IsNullOrEmpty(message.data))
            {
                ReturnOutput("No command specified.", message.task_id);
                return;
            }

            string decodedData;
            try
            {
                decodedData = Misc.Base64Decode(message.data);
            }
            catch (Exception ex)
            {
                ReturnOutput($"Failed to decode command: {ex.Message}", message.task_id);
                return;
            }

            if (string.IsNullOrWhiteSpace(decodedData))
            {
                ReturnOutput("No command specified.", message.task_id);
                return;
            }

            var parts = Misc.SplitCommandLine(decodedData);
            if (parts.Length == 0)
            {
                ReturnOutput("No command specified.", message.task_id);
                return;
            }

            var actions = new Dictionary<string, Action>(StringComparer.OrdinalIgnoreCase)
            {
                ["get"] = () => StartDownload(message.task_id, decodedData),
                ["ls"] = () => ListDirectories(message.task_id, decodedData),
                ["cd"] = () => ChangeDirectory(message.task_id, decodedData),
                ["pwd"] = () => ReturnOutput(client.WorkingDirectory, message.task_id),
                ["put"] = () => StartUpload(message.task_id, decodedData),
                ["bye"] = () => Disconnect(message.task_id),
                ["exit"] = () => Disconnect(message.task_id),
                ["mkdir"] = () => CreateDirectory(message.task_id, decodedData),
                ["delete"] = () => DeleteObject(message.task_id, decodedData),
                ["rmdir"] = () => DeleteObject(message.task_id, decodedData),
                ["cat"] = () => CatFile(message.task_id, decodedData),
                ["help"] = () => GetHelp(message.task_id),
            };

            if (!actions.TryGetValue(parts[0], out var action))
            {
                GetHelp(message.task_id);
                return;
            }

            action();
        }

        public async Task HandleNextMessage(ServerTaskingResponse response)
        {
            if (uploadJobs.ContainsKey(response.task_id))
            {
                await HandleUploadMessage(response);
            }
            else if (downloadJobs.ContainsKey(response.task_id))
            {
                await HandleDownloadMessage(response);
            }
        }

        internal static (string Host, int Port) ParseHostAndPort(string host)
        {
            if (host.StartsWith('['))
            {
                int closeBracket = host.IndexOf(']');
                if (closeBracket > 1)
                {
                    string ipv6Host = host.Substring(1, closeBracket - 1);
                    if (closeBracket + 2 < host.Length &&
                        host[closeBracket + 1] == ':' &&
                        int.TryParse(host.Substring(closeBracket + 2), out int bracketPort) &&
                        bracketPort >= MinPort &&
                        bracketPort <= MaxPort)
                    {
                        return (ipv6Host, bracketPort);
                    }

                    return (ipv6Host, DefaultSftpPort);
                }
            }

            int colonIndex = host.LastIndexOf(':');
            if (colonIndex > 0 &&
                host.IndexOf(':') == colonIndex &&
                colonIndex < host.Length - 1 &&
                int.TryParse(host.Substring(colonIndex + 1), out int parsedPort) &&
                parsedPort >= MinPort &&
                parsedPort <= MaxPort)
            {
                return (host.Substring(0, colonIndex), parsedPort);
            }

            return (host, DefaultSftpPort);
        }

        internal static string FormatPermissions(SftpFileEntry file)
        {
            string typeFlag = file.IsSymbolicLink ? "s" : (file.IsDirectory ? "d" : "-");
            return typeFlag +
                $"{(file.OwnerCanRead ? "r" : "-")}{(file.OwnerCanWrite ? "w" : "-")}{(file.OwnerCanExecute ? "x" : "-")}" +
                $"{(file.GroupCanRead ? "r" : "-")}{(file.GroupCanWrite ? "w" : "-")}{(file.GroupCanExecute ? "x" : "-")}" +
                $"{(file.OthersCanRead ? "r" : "-")}{(file.OthersCanWrite ? "w" : "-")}{(file.OthersCanExecute ? "x" : "-")}";
        }

        internal static string GetStatusBar(int chunk_num, int total_chunks)
        {
            if (total_chunks <= 0)
            {
                return $"[{new string('-', StatusBarWidth)}] 0%";
            }

            double progress = Math.Clamp((double)chunk_num / total_chunks, 0.0, 1.0);
            int filledBars = (int)(progress * StatusBarWidth);
            int emptyBars = StatusBarWidth - filledBars;

            string bar = new string('#', filledBars) + new string('-', emptyBars);
            return $"[{bar}] {progress:P0}";
        }

        private async Task HandleDownloadMessage(ServerTaskingResponse response)
        {
            if (!downloadJobs.TryGetValue(response.task_id, out var downloadJob))
            {
                return;
            }

            if (response.status != "success")
            {
                ReturnOutput("An error occurred while communicating with the server.", downloadJob.task_id);
                CompleteFileJob(downloadJob.task_id);
                return;
            }

            if (string.IsNullOrEmpty(downloadJob.file_id))
            {
                downloadJob.file_id = response.file_id;
            }

            downloadJob.chunk_num++;
            bool isCompleted = downloadJob.chunk_num == downloadJob.total_chunks;

            var downloadResponse = new DownloadTaskResponse
            {
                task_id = response.task_id,
                download = new DownloadTaskResponseData
                {
                    is_screenshot = false,
                    host = string.Empty,
                    file_id = downloadJob.file_id,
                    full_path = downloadJob.path,
                    chunk_num = downloadJob.chunk_num,
                },
                user_output = isCompleted
                    ? JsonSerializer.Serialize(
                        new SftpTransferOutput
                        {
                            Action = "download",
                            Path = downloadJob.path,
                            FileId = downloadJob.file_id,
                            Chunks = downloadJob.total_chunks,
                            Completed = true,
                        },
                        SftpJsonContext.Default.SftpTransferOutput)
                    : string.Empty,
                completed = false,
            };

            string chunk = await DownloadNextChunk(downloadJob);
            if (string.IsNullOrEmpty(chunk))
            {
                ReturnOutput("Empty chunk received from server.", downloadJob.task_id);
                CompleteFileJob(downloadJob.task_id);
                return;
            }

            downloadResponse.download.chunk_data = chunk;
            messageManager.AddTaskResponse(downloadResponse.ToJson());
            ReturnOutput(GetStatusBar(downloadJob.chunk_num, downloadJob.total_chunks), downloadJob.task_id);

            if (isCompleted)
            {
                ReturnOutput($"{downloadJob.path} downloaded", downloadJob.task_id);
                CompleteFileJob(response.task_id);
            }
        }

        private async Task<string> DownloadNextChunk(SftpFileJob job)
        {
            if (job is null || job.stream is null)
            {
                return string.Empty;
            }

            try
            {
                long totalBytesRead = (long)job.chunk_size * (job.chunk_num - 1);
                long remainingBytes = job.stream.Length - totalBytesRead;
                int bufferSize = (int)Math.Min(job.chunk_size, remainingBytes);
                if (bufferSize <= 0)
                {
                    job.complete = true;
                    ReturnOutput("No data read from stream, but no error returned.", job.task_id);
                    return string.Empty;
                }

                byte[] buffer = new byte[bufferSize];
                job.stream.Seek(job.bytesRead, SeekOrigin.Begin);
                int bytesRead = await job.stream.ReadAsync(buffer, 0, bufferSize);
                if (bytesRead <= 0)
                {
                    job.complete = true;
                    return string.Empty;
                }

                job.bytesRead += bytesRead;
                string chunk = Convert.ToBase64String(buffer, 0, bytesRead);

                if (job.bytesRead >= job.stream.Length)
                {
                    job.complete = true;
                }

                return chunk;
            }
            catch (Exception e)
            {
                job.complete = true;
                ReturnOutput(e.ToString(), job.task_id);
                return string.Empty;
            }
        }

        private async Task HandleUploadMessage(ServerTaskingResponse response)
        {
            if (!uploadJobs.TryGetValue(response.task_id, out var uploadJob))
            {
                return;
            }

            if (uploadJob.total_chunks == 0)
            {
                if (response.total_chunks == 0)
                {
                    ReturnOutput("Failed to get number of chunks", response.task_id);
                    CompleteFileJob(response.task_id);
                    return;
                }

                uploadJob.total_chunks = response.total_chunks;
            }

            if (string.IsNullOrEmpty(response.chunk_data))
            {
                ReturnOutput("No chunk data received from server", response.task_id);
                CompleteFileJob(response.task_id);
                return;
            }

            byte[] decodedChunk;
            try
            {
                decodedChunk = Convert.FromBase64String(response.chunk_data);
            }
            catch (FormatException ex)
            {
                ReturnOutput($"Failed to decode chunk data: {ex.Message}", response.task_id);
                messageManager.WriteError(response.task_id, $"Failed to decode chunk data: {ex.Message}", "invalid_base64", completed: false);
                CompleteFileJob(response.task_id);
                return;
            }

            if (!await UploadNextChunk(decodedChunk, uploadJob))
            {
                ReturnOutput("Failed to write chunk contents to stream.", response.task_id);
                CompleteFileJob(response.task_id);
                return;
            }

            uploadJob.chunk_num++;
            ReturnOutput(GetStatusBar(uploadJob.chunk_num, uploadJob.total_chunks), uploadJob.task_id);

            UploadTaskResponse ur;
            if (response.chunk_num == uploadJob.total_chunks)
            {
                ur = new UploadTaskResponse
                {
                    task_id = response.task_id,
                    upload = new UploadTaskResponseData
                    {
                        file_id = uploadJob.file_id,
                        full_path = uploadJob.path,
                    },
                    user_output = JsonSerializer.Serialize(
                        new SftpTransferOutput
                        {
                            Action = "upload",
                            Path = uploadJob.path,
                            FileId = uploadJob.file_id,
                            Chunks = uploadJob.total_chunks,
                            Completed = true,
                        },
                        SftpJsonContext.Default.SftpTransferOutput),
                    completed = false,
                };
                CompleteFileJob(response.task_id);
                ReturnOutput($"Successfully uploaded file to {uploadJob.path}", uploadJob.task_id);
            }
            else
            {
                ur = new UploadTaskResponse
                {
                    task_id = response.task_id,
                    upload = new UploadTaskResponseData
                    {
                        chunk_num = uploadJob.chunk_num,
                        file_id = uploadJob.file_id,
                        chunk_size = uploadJob.chunk_size,
                        full_path = uploadJob.path,
                    },
                };
            }

            messageManager.AddTaskResponse(ur.ToJson());
        }

        private void CompleteFileJob(string task_id)
        {
            if (uploadJobs.TryRemove(task_id, out var uploadJob) && uploadJob?.stream is not null)
            {
                try { uploadJob.stream.Close(); } catch { }
                try { uploadJob.stream.Dispose(); } catch { }
            }

            if (downloadJobs.TryRemove(task_id, out var downloadJob) && downloadJob?.stream is not null)
            {
                try { downloadJob.stream.Close(); } catch { }
                try { downloadJob.stream.Dispose(); } catch { }
            }
        }

        private async Task<bool> UploadNextChunk(byte[] bytes, SftpFileJob job)
        {
            if (job is null || job.stream is null)
            {
                return false;
            }

            try
            {
                await job.stream.WriteAsync(bytes, 0, bytes.Length);
                return true;
            }
            catch (Exception e)
            {
                ReturnOutput(e.ToString(), job.task_id);
                return false;
            }
        }

        private void CreateDirectory(string task_id, string args)
        {
            var parts = Misc.SplitCommandLine(args);
            string targetDir = parts.Length >= 2 ? PathHelper.StripEnclosingQuotes(parts[1]) : string.Empty;
            if (string.IsNullOrEmpty(targetDir) || targetDir == ".")
            {
                ReturnOutput("Please specify a valid directory", task_id);
                return;
            }

            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            try
            {
                client.CreateDirectory(targetDir);
                ReturnOutput("Successfully created directory", task_id);
            }
            catch (Exception e)
            {
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private async Task Connect(string task_id, SftpArgs args, CancellationToken ct)
        {
            var (hostname, port) = ParseHostAndPort(args.hostname ?? string.Empty);

            ISftpSession? session = null;
            PrivateKeyFile? pkf = null;
            try
            {
                AuthenticationMethod authMethod;
                if (!string.IsNullOrEmpty(args.keypath))
                {
                    string expandedKeyPath = PathHelper.ExpandPath(args.keypath);
                    pkf = string.IsNullOrEmpty(args.password)
                        ? new PrivateKeyFile(expandedKeyPath)
                        : new PrivateKeyFile(expandedKeyPath, args.password);
                    authMethod = new PrivateKeyAuthenticationMethod(args.username, [pkf]);
                }
                else
                {
                    authMethod = new PasswordAuthenticationMethod(args.username, args.password ?? string.Empty);
                }

                ConnectionInfo ci = new(hostname, port, args.username, authMethod);
                session = _sessionFactory(ci, pkf);
                pkf = null; // Ownership transferred to session

                await session.ConnectAsync(ct);

                if (session.IsConnected && sessions.TryAdd(task_id, session))
                {
                    string guid = Guid.NewGuid().ToString();
                    ReturnOutput($"Successfully initiated session {session.Username}@{session.Host} - {guid}", task_id);
                    return;
                }

                session.Dispose();
                messageManager.WriteError(task_id, "Failed to establish SFTP session.", "sftp_error");
            }
            catch (Exception e)
            {
                session?.Dispose();
                pkf?.Dispose();
                messageManager.WriteError(task_id, e.ToString(), "sftp_error");
            }
        }

        private void Disconnect(string task_id)
        {
            CompleteFileJob(task_id);

            if (sessions.TryRemove(task_id, out var client))
            {
                client.Dispose();
            }

            messageManager.AddInteractMessage(new InteractMessage
            {
                task_id = task_id,
                data = Misc.Base64Encode("Goodbye." + Environment.NewLine),
                message_type = InteractiveMessageType.Exit,
            });
            messageManager.WriteComplete(task_id);
        }

        private void ListDirectories(string task_id, string args)
        {
            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            var parts = Misc.SplitCommandLine(args);
            try
            {
                string rawArg = parts.Length >= 2 ? PathHelper.StripEnclosingQuotes(parts[1]) : string.Empty;
                string path = (string.IsNullOrEmpty(rawArg) || rawArg == ".")
                    ? client.WorkingDirectory
                    : rawArg;

                var files = client.ListDirectory(path);
                StringBuilder sb = new(path + Environment.NewLine);
                foreach (SftpFileEntry file in files)
                {
                    sb.AppendLine($"{FormatPermissions(file)} {file.Size.ToString().PadLeft(10)} {file.LastAccessTime} {file.Name}");
                }

                ReturnOutput(sb.ToString(), task_id);
            }
            catch (Exception e)
            {
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private void ChangeDirectory(string task_id, string args)
        {
            var parts = Misc.SplitCommandLine(args);
            string targetDir = parts.Length >= 2 ? PathHelper.StripEnclosingQuotes(parts[1]) : string.Empty;
            if (string.IsNullOrEmpty(targetDir) || targetDir == ".")
            {
                ReturnOutput("Please specify a valid directory", task_id);
                return;
            }

            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            try
            {
                client.ChangeDirectory(targetDir);
                ReturnOutput($"Successfully changed directory to: {client.WorkingDirectory}", task_id);
            }
            catch (Exception e)
            {
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private void DeleteObject(string task_id, string args)
        {
            var parts = Misc.SplitCommandLine(args);
            string targetPath = parts.Length >= 2 ? PathHelper.StripEnclosingQuotes(parts[1]) : string.Empty;
            if (string.IsNullOrEmpty(targetPath) || targetPath == ".")
            {
                ReturnOutput("Please specify a valid file/directory", task_id);
                return;
            }

            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            try
            {
                client.Delete(targetPath);
                ReturnOutput($"Successfully deleted {targetPath}", task_id);
            }
            catch (Exception e)
            {
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private void GetHelp(string task_id)
        {
            string helpText = string.Join(Environment.NewLine,
                "Available SFTP commands:",
                "  get <remote_path>               - Download a remote file",
                "  put <file_id> <remote_path>     - Upload a file to the remote path",
                "  ls [path]                       - List directory contents",
                "  cd <path>                       - Change working directory",
                "  pwd                             - Print current working directory",
                "  mkdir <path>                    - Create a directory",
                "  delete <path> / rmdir <path>    - Delete a file or directory",
                "  cat <remote_path>               - Display contents of a remote file",
                "  exit / bye                      - Disconnect the SFTP session",
                "  help                            - Display this help message");
            ReturnOutput(helpText, task_id);
        }

        private void CatFile(string task_id, string args)
        {
            var parts = Misc.SplitCommandLine(args);
            string targetFile = parts.Length >= 2 ? PathHelper.StripEnclosingQuotes(parts[1]) : string.Empty;
            if (string.IsNullOrEmpty(targetFile) || targetFile == ".")
            {
                ReturnOutput("Please specify a valid file", task_id);
                return;
            }

            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            try
            {
                using var remoteFileStream = client.OpenRead(targetFile);
                using var textReader = new StreamReader(remoteFileStream);
                ReturnOutput(textReader.ReadToEnd(), task_id);
            }
            catch (Exception e)
            {
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private void StartDownload(string task_id, string args)
        {
            var parts = Misc.SplitCommandLine(args);
            string remoteFile = parts.Length >= 2 ? PathHelper.StripEnclosingQuotes(parts[1]) : string.Empty;
            if (string.IsNullOrEmpty(remoteFile) || remoteFile == ".")
            {
                ReturnOutput("Please specify a valid file", task_id);
                return;
            }

            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            Stream? stream = null;
            try
            {
                stream = client.OpenRead(remoteFile);
                SftpFileJob job = new(task_id, stream, remoteFile, agentConfig.chunk_size);
                if (!job.SetTotalChunks(stream.Length))
                {
                    stream.Dispose();
                    ReturnOutput("Failed to get file size.", task_id);
                    return;
                }

                if (!downloadJobs.TryAdd(task_id, job))
                {
                    stream.Dispose();
                    ReturnOutput("A download job is already in progress for this session.", task_id);
                    return;
                }

                messageManager.AddTaskResponse(new DownloadTaskResponse
                {
                    user_output = "",
                    download = new DownloadTaskResponseData
                    {
                        total_chunks = job.total_chunks,
                        full_path = remoteFile,
                        chunk_num = 0,
                        chunk_data = string.Empty,
                        is_screenshot = false,
                        host = "",
                    },
                    status = "processed",
                    task_id = job.task_id,
                    completed = false,
                }.ToJson());
                ReturnOutput("Get started.", task_id);
            }
            catch (Exception e)
            {
                stream?.Dispose();
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private void StartUpload(string task_id, string args)
        {
            var parts = Misc.SplitCommandLine(args);
            if (parts.Length < 3)
            {
                ReturnOutput("Please specify a valid file_id and remote path.", task_id);
                return;
            }

            string fileId = PathHelper.StripEnclosingQuotes(parts[1]);
            string remotePath = PathHelper.StripEnclosingQuotes(parts[2]);
            if (string.IsNullOrEmpty(fileId) || string.IsNullOrEmpty(remotePath))
            {
                ReturnOutput("Please specify a valid file_id and remote path.", task_id);
                return;
            }

            if (!sessions.TryGetValue(task_id, out var client))
            {
                ReturnOutput("Session not found.", task_id);
                return;
            }

            Stream? stream = null;
            try
            {
                stream = client.OpenWrite(remotePath);
                SftpFileJob job = new(task_id, stream, remotePath, agentConfig.chunk_size)
                {
                    file_id = fileId,
                    chunk_num = 1,
                };

                if (!uploadJobs.TryAdd(task_id, job))
                {
                    stream.Dispose();
                    ReturnOutput("An upload job is already in progress for this session.", task_id);
                    return;
                }

                messageManager.AddTaskResponse(new UploadTaskResponse
                {
                    task_id = job.task_id,
                    upload = new UploadTaskResponseData
                    {
                        chunk_size = job.chunk_size,
                        chunk_num = job.chunk_num,
                        file_id = fileId,
                        full_path = remotePath,
                    },
                }.ToJson());
                ReturnOutput("Put started.", task_id);
            }
            catch (Exception e)
            {
                stream?.Dispose();
                ReturnOutput(e.ToString(), task_id);
            }
        }

        private void ReturnOutput(string message, string task_id)
        {
            messageManager.AddInteractMessage(new InteractMessage
            {
                task_id = task_id,
                data = Misc.Base64Encode(message + Environment.NewLine),
                message_type = InteractiveMessageType.Output,
            });
        }
    }
}
