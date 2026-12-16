namespace Agent.Profiles
{
    internal sealed class GitHubProfileConfig
    {
        public string Token { get; init; } = string.Empty;
        public string Owner { get; init; } = string.Empty;
        public string Repo { get; init; } = string.Empty;
        public int ServerIssue { get; init; } = 1;
        public int ClientIssue { get; init; } = 2;

        public static GitHubProfileConfig Default { get; } = new()
        {
            Token = "",
            Owner = "",
            Repo = "",
            ServerIssue = 1,
            ClientIssue = 2,
        };
    }
}
