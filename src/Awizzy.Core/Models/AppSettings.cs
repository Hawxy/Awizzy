namespace Awizzy.Core.Models;

public class AppSettings
{
    /// <summary>How long before credential expiry an active session is refreshed.</summary>
    public TimeSpan RefreshMargin { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Overrides the AWS credentials file location. Null means the standard resolution
    /// (AWS_SHARED_CREDENTIALS_FILE, then ~/.aws/credentials).</summary>
    public string? CredentialsFilePath { get; set; }

    public ThemeMode Theme { get; set; } = ThemeMode.System;

    /// <summary>Whether the local MCP server is exposed on the loopback interface.</summary>
    public bool McpServerEnabled { get; set; }

    public int McpServerPort { get; set; } = 52100;

    /// <summary>Sessions (as AccountId/RoleName keys) excluded from MCP control: still listed,
    /// but MCP tools refuse to start or stop them or issue console URLs.</summary>
    public List<string> McpExcludedRoles { get; set; } = [];

    /// <summary>Sessions (as AccountId/RoleName keys) the user starred in the session table.</summary>
    public List<string> FavoriteRoles { get; set; } = [];

    /// <summary>Identifies this install as the owner of the branches it creates (awizzy-owner tag),
    /// so it only reuses or deletes its own.</summary>
    public Guid InstallationId { get; set; } = Guid.NewGuid();

    /// <summary>Sessions (as AccountId/RoleName keys) allowed to create, delete, and connect to
    /// Aurora branches through MCP. Opt-in, since branches copy the source cluster's data.</summary>
    public List<string> BranchingEnabledRoles { get; set; } = [];

    /// <summary>Longest TTL Awizzy will request for a new branch.</summary>
    public TimeSpan MaxBranchTtl { get; set; } = TimeSpan.FromHours(24);

    public BranchConnectivityMode BranchConnectivity { get; set; } = BranchConnectivityMode.Auto;

    /// <summary>SSM-managed bastion hosts used for branch port forwarding, at most one per VPC.</summary>
    public List<BranchBastion> BranchBastions { get; set; } = [];

    /// <summary>Database user the branches window last connected as.</summary>
    public string? BranchDbUser { get; set; }
}
