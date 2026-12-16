using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles;
using Octokit;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class GitHubProfileMockTests
    {
        private class MethodRoutingProxy : DispatchProxy
        {
            public Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                ArgumentNullException.ThrowIfNull(targetMethod);
                if (Handler is null)
                {
                    throw new NotImplementedException(targetMethod.Name);
                }

                return Handler(targetMethod, args);
            }

            public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
            {
                object proxy = DispatchProxy.Create<T, MethodRoutingProxy>()!;
                ((MethodRoutingProxy)proxy).Handler = handler;
                return (T)proxy;
            }
        }

        private static IssueComment CreateFakeComment(long id, string body)
        {
            return new IssueComment(
                id: id,
                nodeId: $"node-{id}",
                url: "https://api.github.invalid/comment",
                htmlUrl: "https://github.invalid/comment",
                body: body,
                createdAt: DateTimeOffset.UtcNow,
                updatedAt: null,
                user: null,
                reactions: null,
                authorAssociation: AuthorAssociation.Owner);
        }

        private static Reference CreateFakeReference(string refName, string sha)
        {
            return new Reference(
                @ref: refName,
                nodeId: "ref-node",
                url: "https://api.github.invalid/ref",
                @object: new TagObject("obj-node", "https://api.github.invalid/obj", refName, refName, sha, null, null, TaggedType.Commit));
        }

        private static RepositoryContentChangeSet CreateFakeChangeSet(string commitSha)
        {
            var commit = new Commit(
                nodeId: "c-node",
                url: "https://api.github.invalid/commit",
                label: null,
                @ref: null,
                sha: commitSha,
                user: null,
                repository: null,
                message: "msg",
                author: null,
                committer: null,
                tree: null,
                parents: Array.Empty<GitReference>(),
                commentCount: 0,
                verification: null);
            return new RepositoryContentChangeSet(content: null, commit: commit);
        }

        private static Branch CreateFakeBranch(string name, string sha)
        {
            var commit = new GitReference(
                nodeId: "gr-node",
                url: "https://api.github.invalid/ref",
                label: name,
                @ref: name,
                sha: sha,
                user: null,
                repository: null);
            return new Branch(name: name, commit: commit, @protected: false);
        }

        private static RepositoryContent CreateFakeFileContent(
            string name,
            string? content,
            string sha = "file-sha",
            string? encoding = "base64",
            int? size = null)
        {
            string? encodedContent = encoding == "base64" && content is not null
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes(content))
                : content;
            return new RepositoryContent(
                name: name,
                path: name,
                sha: sha,
                size: size ?? (content?.Length ?? 0),
                type: ContentType.File,
                downloadUrl: null,
                url: null,
                gitUrl: null,
                htmlUrl: null,
                encoding: encoding,
                encodedContent: encodedContent,
                target: null,
                submoduleGitUrl: null);
        }

        private static Repository CreateFakeRepository(string defaultBranch)
        {
            return new Repository(
                url: "https://api.github.invalid/repo",
                htmlUrl: "https://github.invalid/repo",
                cloneUrl: null,
                gitUrl: null,
                sshUrl: null,
                svnUrl: null,
                mirrorUrl: null,
                archiveUrl: null,
                id: 1,
                nodeId: "repo-node",
                owner: null,
                name: "c2-repo",
                fullName: "octo-owner/c2-repo",
                isTemplate: false,
                description: null,
                homepage: null,
                language: null,
                @private: true,
                fork: false,
                forksCount: 0,
                stargazersCount: 0,
                defaultBranch: defaultBranch,
                openIssuesCount: 0,
                pushedAt: null,
                createdAt: DateTimeOffset.UtcNow,
                updatedAt: DateTimeOffset.UtcNow,
                permissions: null,
                parent: null,
                source: null,
                license: null,
                hasDiscussions: false,
                hasIssues: true,
                hasWiki: false,
                hasDownloads: false,
                hasPages: false,
                subscribersCount: 0,
                size: 0,
                allowRebaseMerge: null,
                allowSquashMerge: null,
                allowMergeCommit: null,
                archived: false,
                watchersCount: 0,
                deleteBranchOnMerge: null,
                visibility: RepositoryVisibility.Private,
                topics: Array.Empty<string>(),
                allowAutoMerge: null,
                allowUpdateBranch: null,
                webCommitSignoffRequired: null,
                securityAndAnalysis: null);
        }

        private static IResponse CreateFakeApiResponse(HttpStatusCode statusCode, string body)
        {
            var headers = new Dictionary<string, string>();
            return MethodRoutingProxy.Create<IResponse>((method, _) => method.Name switch
            {
                "get_StatusCode" => statusCode,
                "get_Body" => body,
                "get_Headers" => headers,
                "get_ApiInfo" => new ApiInfo(new Dictionary<string, Uri>(), Array.Empty<string>(), Array.Empty<string>(), null, new RateLimit(5000, 4999, 0)),
                "get_ContentType" => "application/json",
                _ => throw new NotImplementedException(method.Name),
            });
        }

        [TestMethod]
        public async Task Checkin_PostsEncryptedCommentIgnoresOtherAgentsDeletesOwnCommentAndReturnsResponse()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);

            var otherConfig = new TestAgentConfig { psk = config.psk };
            var otherCrypto = new AgentCrypto(otherConfig, logger);

            var createdComments = new List<(string Owner, string Repo, int Issue, string Body)>();
            var deletedCommentIds = new List<long>();
            var serverComments = new List<IssueComment>
            {
                CreateFakeComment(100, otherCrypto.Encrypt("{\"status\":\"success\",\"id\":\"other-agent\"}")),
                CreateFakeComment(101, "not-base64-comment"),
                CreateFakeComment(102, crypto.Encrypt(JsonSerializer.Serialize(new CheckinResponse
                {
                    status = "success",
                    action = "checkin",
                    id = "gh-callback-77",
                }))),
            };

            IIssueCommentsClient commentClient = MethodRoutingProxy.Create<IIssueCommentsClient>((method, args) => method.Name switch
            {
                nameof(IIssueCommentsClient.Create) => HandleCreate(args!),
                nameof(IIssueCommentsClient.GetAllForIssue) => Task.FromResult<IReadOnlyList<IssueComment>>(serverComments.ToList()),
                nameof(IIssueCommentsClient.Delete) => HandleDelete(args!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<IssueComment> HandleCreate(object?[] args)
            {
                createdComments.Add(((string)args[0]!, (string)args[1]!, (int)args[2]!, (string)args[3]!));
                return Task.FromResult(CreateFakeComment(200, (string)args[3]!));
            }

            Task HandleDelete(object?[] args)
            {
                deletedCommentIds.Add((long)args[2]!);
                return Task.CompletedTask;
            }

            IIssuesClient issuesClient = MethodRoutingProxy.Create<IIssuesClient>((method, _) => method.Name switch
            {
                "get_Comment" => commentClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IGitHubClient ghClient = MethodRoutingProxy.Create<IGitHubClient>((method, _) => method.Name switch
            {
                "get_Issue" => issuesClient,
                _ => throw new NotImplementedException(method.Name),
            });

            var profile = new GitHub(config, crypto, logger, mm, ghClient, "octo-owner", "c2-repo", serverIssue: 1, clientIssue: 2, pollDelayMs: 1);

            // Act
            CheckinResponse response = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });

            // Assert
            Assert.AreEqual("success", response.status);
            Assert.AreEqual("gh-callback-77", response.id);
            Assert.AreEqual(1, createdComments.Count);
            Assert.AreEqual("octo-owner", createdComments[0].Owner);
            Assert.AreEqual("c2-repo", createdComments[0].Repo);
            Assert.AreEqual(2, createdComments[0].Issue);
            StringAssert.Contains(crypto.Decrypt(createdComments[0].Body), "\"action\":\"checkin\"");
            CollectionAssert.AreEqual(new long[] { 102 }, deletedCommentIds);
        }

        [TestMethod]
        public async Task StartBeacon_CreatesBranchUploadsServerTxtReadsClientTxtAndDeletesBranch()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            mm.Write("gh-output-data", "gh-prev", completed: true);

            string? uploadedServerTxt = null;
            string? createdRef = null;
            string? deletedRef = null;
            int branchPolls = 0;

            string encryptedTasking = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask> { new ServerTask { id = "gh-task-1", command = "pwd", parameters = "{}" } },
            }));

            IReferencesClient refsClient = MethodRoutingProxy.Create<IReferencesClient>((method, args) => method.Name switch
            {
                nameof(IReferencesClient.Get) => Task.FromResult(CreateFakeReference("heads/main", "base-sha-000")),
                nameof(IReferencesClient.Create) => HandleRefCreate((NewReference)args![2]!),
                nameof(IReferencesClient.Delete) => HandleRefDelete((string)args![2]!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<Reference> HandleRefCreate(NewReference newRef)
            {
                createdRef = newRef.Ref;
                return Task.FromResult(CreateFakeReference(newRef.Ref, newRef.Sha));
            }

            Task HandleRefDelete(string refName)
            {
                deletedRef = refName;
                return Task.CompletedTask;
            }

            IGitDatabaseClient gitClient = MethodRoutingProxy.Create<IGitDatabaseClient>((method, _) => method.Name switch
            {
                "get_Reference" => refsClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoryContentsClient contentsClient = MethodRoutingProxy.Create<IRepositoryContentsClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryContentsClient.CreateFile) => HandleCreateFile((CreateFileRequest)args![3]!),
                nameof(IRepositoryContentsClient.GetAllContentsByRef) => Task.FromResult<IReadOnlyList<RepositoryContent>>(
                    new[] { CreateFakeFileContent("client.txt", encryptedTasking) }),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<RepositoryContentChangeSet> HandleCreateFile(CreateFileRequest req)
            {
                uploadedServerTxt = req.Content;
                return Task.FromResult(CreateFakeChangeSet("agent-commit-sha-1"));
            }

            IRepositoryBranchesClient branchesClient = MethodRoutingProxy.Create<IRepositoryBranchesClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryBranchesClient.Get) => HandleBranchGet((string)args![2]!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<Branch> HandleBranchGet(string branchName)
            {
                branchPolls++;
                string sha = branchPolls == 1 ? "agent-commit-sha-1" : "server-reply-sha-2";
                return Task.FromResult(CreateFakeBranch(branchName, sha));
            }

            IRepositoriesClient reposClient = MethodRoutingProxy.Create<IRepositoriesClient>((method, _) => method.Name switch
            {
                nameof(IRepositoriesClient.Get) => Task.FromResult(CreateFakeRepository("main")),
                "get_Content" => contentsClient,
                "get_Branch" => branchesClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IGitHubClient ghClient = MethodRoutingProxy.Create<IGitHubClient>((method, _) => method.Name switch
            {
                "get_Git" => gitClient,
                "get_Repository" => reposClient,
                _ => throw new NotImplementedException(method.Name),
            });

            var profile = new GitHub(config, crypto, logger, mm, ghClient, "octo-owner", "c2-repo", serverIssue: 1, clientIssue: 2, pollDelayMs: 1);

            GetTaskingResponse? receivedTasking = null;
            profile.SetTaskingReceived += (_, args) =>
            {
                receivedTasking = args.tasking_response;
                profile.StopBeacon();
            };

            // Act
            await profile.StartBeacon().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.AreEqual($"refs/heads/{config.uuid}", createdRef);
            Assert.AreEqual($"heads/{config.uuid}", deletedRef);
            Assert.AreEqual(
                $"repos/octo-owner/c2-repo/git/refs/heads/{config.uuid}",
                ApiUrls.Reference("octo-owner", "c2-repo", deletedRef!).ToString());
            Assert.IsNotNull(uploadedServerTxt);
            // Octokit's CreateFileRequest base64-encodes Content by default
            string decodedEncrypted = Encoding.UTF8.GetString(Convert.FromBase64String(uploadedServerTxt));
            StringAssert.Contains(crypto.Decrypt(decodedEncrypted), "gh-output-data");
            Assert.AreEqual(2, branchPolls);
            Assert.IsNotNull(receivedTasking);
            Assert.AreEqual(1, receivedTasking.tasks.Count);
            Assert.AreEqual("gh-task-1", receivedTasking.tasks[0].id);
        }

        [TestMethod]
        public async Task StartBeacon_UsesRepositoryDefaultBranchAndUpdatesExistingServerTxt()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            mm.Write("gh-master-output", "gh-prev-2", completed: true);

            string? requestedBaseRef = null;
            string? deletedRef = null;
            UpdateFileRequest? capturedUpdateRequest = null;
            int repoGetCalls = 0;

            string encryptedTasking = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask> { new ServerTask { id = "gh-master-task", command = "whoami", parameters = "{}" } },
            }));

            IReferencesClient refsClient = MethodRoutingProxy.Create<IReferencesClient>((method, args) => method.Name switch
            {
                nameof(IReferencesClient.Get) => HandleRefGet((string)args![2]!),
                nameof(IReferencesClient.Create) => Task.FromResult(CreateFakeReference(((NewReference)args![2]!).Ref, ((NewReference)args[2]!).Sha)),
                nameof(IReferencesClient.Delete) => HandleRefDelete((string)args![2]!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<Reference> HandleRefGet(string refName)
            {
                requestedBaseRef = refName;
                return Task.FromResult(CreateFakeReference(refName, "master-sha-111"));
            }

            Task HandleRefDelete(string refName)
            {
                deletedRef = refName;
                return Task.CompletedTask;
            }

            IGitDatabaseClient gitClient = MethodRoutingProxy.Create<IGitDatabaseClient>((method, _) => method.Name switch
            {
                "get_Reference" => refsClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoryContentsClient contentsClient = MethodRoutingProxy.Create<IRepositoryContentsClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryContentsClient.CreateFile) => Task.FromException<RepositoryContentChangeSet>(
                    new ApiValidationException(CreateFakeApiResponse(HttpStatusCode.UnprocessableEntity, "{\"message\":\"Invalid request. \\\"sha\\\" wasn't supplied.\"}"))),
                nameof(IRepositoryContentsClient.UpdateFile) => HandleUpdateFile((UpdateFileRequest)args![3]!),
                nameof(IRepositoryContentsClient.GetAllContentsByRef) => HandleGetContents((string)args![2]!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<RepositoryContentChangeSet> HandleUpdateFile(UpdateFileRequest req)
            {
                capturedUpdateRequest = req;
                return Task.FromResult(CreateFakeChangeSet("agent-update-sha-1"));
            }

            Task<IReadOnlyList<RepositoryContent>> HandleGetContents(string path)
            {
                if (path == "server.txt")
                {
                    return Task.FromResult<IReadOnlyList<RepositoryContent>>(
                        new[] { CreateFakeFileContent("server.txt", "stale", sha: "existing-server-blob-sha") });
                }

                return Task.FromResult<IReadOnlyList<RepositoryContent>>(
                    new[] { CreateFakeFileContent("client.txt", encryptedTasking) });
            }

            IRepositoryBranchesClient branchesClient = MethodRoutingProxy.Create<IRepositoryBranchesClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryBranchesClient.Get) => Task.FromResult(CreateFakeBranch((string)args![2]!, "server-reply-sha-2")),
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoriesClient reposClient = MethodRoutingProxy.Create<IRepositoriesClient>((method, _) => method.Name switch
            {
                nameof(IRepositoriesClient.Get) => HandleRepoGet(),
                "get_Content" => contentsClient,
                "get_Branch" => branchesClient,
                _ => throw new NotImplementedException(method.Name),
            });

            Task<Repository> HandleRepoGet()
            {
                repoGetCalls++;
                return Task.FromResult(CreateFakeRepository("master"));
            }

            IGitHubClient ghClient = MethodRoutingProxy.Create<IGitHubClient>((method, _) => method.Name switch
            {
                "get_Git" => gitClient,
                "get_Repository" => reposClient,
                _ => throw new NotImplementedException(method.Name),
            });

            var profile = new GitHub(config, crypto, logger, mm, ghClient, "octo-owner", "c2-repo", serverIssue: 1, clientIssue: 2, pollDelayMs: 1);

            GetTaskingResponse? receivedTasking = null;
            profile.SetTaskingReceived += (_, args) =>
            {
                receivedTasking = args.tasking_response;
                profile.StopBeacon();
            };

            // Act
            await profile.StartBeacon().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.AreEqual(1, repoGetCalls);
            Assert.AreEqual("heads/master", requestedBaseRef);
            Assert.AreEqual($"heads/{config.uuid}", deletedRef);
            Assert.IsNotNull(capturedUpdateRequest);
            Assert.AreEqual("existing-server-blob-sha", capturedUpdateRequest.Sha);
            Assert.AreEqual(config.uuid, capturedUpdateRequest.Branch);
            string decodedEncrypted = Encoding.UTF8.GetString(Convert.FromBase64String(capturedUpdateRequest.Content));
            StringAssert.Contains(crypto.Decrypt(decodedEncrypted), "gh-master-output");
            Assert.IsNotNull(receivedTasking);
            Assert.AreEqual("gh-master-task", receivedTasking.tasks[0].id);
        }

        [TestMethod]
        public async Task StartBeacon_LargeClientTxtWithEncodingNone_FallsBackToGitBlobApi()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);

            string encryptedTasking = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask> { new ServerTask { id = "gh-large-task", command = "upload", parameters = new string('A', 2048) } },
            }));
            // GitHub Git Blobs API returns base64 wrapped with newlines every 60 chars
            string rawBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(encryptedTasking));
            string lineWrappedBase64 = string.Join("\n", Enumerable.Range(0, (rawBase64.Length + 59) / 60)
                .Select(i => rawBase64.Substring(i * 60, Math.Min(60, rawBase64.Length - i * 60))));

            string? fetchedBlobSha = null;

            IReferencesClient refsClient = MethodRoutingProxy.Create<IReferencesClient>((method, args) => method.Name switch
            {
                nameof(IReferencesClient.Get) => Task.FromResult(CreateFakeReference("heads/main", "base-sha-000")),
                nameof(IReferencesClient.Create) => Task.FromResult(CreateFakeReference(((NewReference)args![2]!).Ref, ((NewReference)args[2]!).Sha)),
                nameof(IReferencesClient.Delete) => Task.CompletedTask,
                _ => throw new NotImplementedException(method.Name),
            });

            IBlobsClient blobsClient = MethodRoutingProxy.Create<IBlobsClient>((method, args) => method.Name switch
            {
                nameof(IBlobsClient.Get) => HandleBlobGet((string)args![2]!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<Blob> HandleBlobGet(string sha)
            {
                fetchedBlobSha = sha;
                return Task.FromResult(new Blob("blob-node", lineWrappedBase64, EncodingType.Base64, sha, encryptedTasking.Length));
            }

            IGitDatabaseClient gitClient = MethodRoutingProxy.Create<IGitDatabaseClient>((method, _) => method.Name switch
            {
                "get_Reference" => refsClient,
                "get_Blob" => blobsClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoryContentsClient contentsClient = MethodRoutingProxy.Create<IRepositoryContentsClient>((method, _) => method.Name switch
            {
                nameof(IRepositoryContentsClient.CreateFile) => Task.FromResult(CreateFakeChangeSet("agent-commit-sha-1")),
                nameof(IRepositoryContentsClient.GetAllContentsByRef) => Task.FromResult<IReadOnlyList<RepositoryContent>>(
                    new[] { CreateFakeFileContent("client.txt", content: "", sha: "large-client-blob-sha", encoding: "none", size: 2_000_000) }),
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoryBranchesClient branchesClient = MethodRoutingProxy.Create<IRepositoryBranchesClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryBranchesClient.Get) => Task.FromResult(CreateFakeBranch((string)args![2]!, "server-reply-sha-2")),
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoriesClient reposClient = MethodRoutingProxy.Create<IRepositoriesClient>((method, _) => method.Name switch
            {
                nameof(IRepositoriesClient.Get) => Task.FromResult(CreateFakeRepository("main")),
                "get_Content" => contentsClient,
                "get_Branch" => branchesClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IGitHubClient ghClient = MethodRoutingProxy.Create<IGitHubClient>((method, _) => method.Name switch
            {
                "get_Git" => gitClient,
                "get_Repository" => reposClient,
                _ => throw new NotImplementedException(method.Name),
            });

            var profile = new GitHub(config, crypto, logger, mm, ghClient, "octo-owner", "c2-repo", serverIssue: 1, clientIssue: 2, pollDelayMs: 1);

            GetTaskingResponse? receivedTasking = null;
            profile.SetTaskingReceived += (_, args) =>
            {
                receivedTasking = args.tasking_response;
                profile.StopBeacon();
            };

            // Act
            await profile.StartBeacon().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.AreEqual("large-client-blob-sha", fetchedBlobSha);
            Assert.IsNotNull(receivedTasking);
            Assert.AreEqual(1, receivedTasking.tasks.Count);
            Assert.AreEqual("gh-large-task", receivedTasking.tasks[0].id);
        }

        [TestMethod]
        public async Task StartBeacon_LargeClientTxtReturnsForbidden_FallsBackToRootListingAndGitBlobApi()
        {
            // Arrange
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);

            string encryptedTasking = crypto.Encrypt(JsonSerializer.Serialize(new GetTaskingResponse
            {
                action = "get_tasking",
                tasks = new List<ServerTask> { new ServerTask { id = "gh-403-blob-task", command = "load", parameters = "{}" } },
            }));
            string blobBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(encryptedTasking));
            string? fetchedBlobSha = null;

            IReferencesClient refsClient = MethodRoutingProxy.Create<IReferencesClient>((method, args) => method.Name switch
            {
                nameof(IReferencesClient.Get) => Task.FromResult(CreateFakeReference("heads/main", "base-sha-000")),
                nameof(IReferencesClient.Create) => Task.FromResult(CreateFakeReference(((NewReference)args![2]!).Ref, ((NewReference)args[2]!).Sha)),
                nameof(IReferencesClient.Delete) => Task.CompletedTask,
                _ => throw new NotImplementedException(method.Name),
            });

            IBlobsClient blobsClient = MethodRoutingProxy.Create<IBlobsClient>((method, args) => method.Name switch
            {
                nameof(IBlobsClient.Get) => HandleBlobGet((string)args![2]!),
                _ => throw new NotImplementedException(method.Name),
            });

            Task<Blob> HandleBlobGet(string sha)
            {
                fetchedBlobSha = sha;
                return Task.FromResult(new Blob("blob-node", blobBase64, EncodingType.Base64, sha, encryptedTasking.Length));
            }

            IGitDatabaseClient gitClient = MethodRoutingProxy.Create<IGitDatabaseClient>((method, _) => method.Name switch
            {
                "get_Reference" => refsClient,
                "get_Blob" => blobsClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoryContentsClient contentsClient = MethodRoutingProxy.Create<IRepositoryContentsClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryContentsClient.CreateFile) => Task.FromResult(CreateFakeChangeSet("agent-commit-sha-1")),
                nameof(IRepositoryContentsClient.GetAllContentsByRef) => args!.Length == 4
                    ? Task.FromException<IReadOnlyList<RepositoryContent>>(
                        new ForbiddenException(CreateFakeApiResponse(HttpStatusCode.Forbidden, "{\"message\":\"This API returns blobs up to 1 MB in size.\",\"errors\":[{\"code\":\"too_large\"}]}")))
                    : Task.FromResult<IReadOnlyList<RepositoryContent>>(new[]
                    {
                        CreateFakeFileContent("server.txt", content: null, sha: "server-sha", encoding: null, size: 128),
                        CreateFakeFileContent("client.txt", content: null, sha: "large-403-blob-sha", encoding: null, size: 2_500_000),
                    }),
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoryBranchesClient branchesClient = MethodRoutingProxy.Create<IRepositoryBranchesClient>((method, args) => method.Name switch
            {
                nameof(IRepositoryBranchesClient.Get) => Task.FromResult(CreateFakeBranch((string)args![2]!, "server-reply-sha-2")),
                _ => throw new NotImplementedException(method.Name),
            });

            IRepositoriesClient reposClient = MethodRoutingProxy.Create<IRepositoriesClient>((method, _) => method.Name switch
            {
                nameof(IRepositoriesClient.Get) => Task.FromResult(CreateFakeRepository("main")),
                "get_Content" => contentsClient,
                "get_Branch" => branchesClient,
                _ => throw new NotImplementedException(method.Name),
            });

            IGitHubClient ghClient = MethodRoutingProxy.Create<IGitHubClient>((method, _) => method.Name switch
            {
                "get_Git" => gitClient,
                "get_Repository" => reposClient,
                _ => throw new NotImplementedException(method.Name),
            });

            var profile = new GitHub(config, crypto, logger, mm, ghClient, "octo-owner", "c2-repo", serverIssue: 1, clientIssue: 2, pollDelayMs: 1);

            GetTaskingResponse? receivedTasking = null;
            profile.SetTaskingReceived += (_, args) =>
            {
                receivedTasking = args.tasking_response;
                profile.StopBeacon();
            };

            // Act
            await profile.StartBeacon().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.AreEqual("large-403-blob-sha", fetchedBlobSha);
            Assert.IsNotNull(receivedTasking);
            Assert.AreEqual(1, receivedTasking.tasks.Count);
            Assert.AreEqual("gh-403-blob-task", receivedTasking.tasks[0].id);
        }
    }
}
