namespace Awizzy.Core.Models;

public static class AwsRegions
{
    /// <summary>Commercial-partition regions offered in region pickers.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        "us-east-1", "us-east-2", "us-west-1", "us-west-2",
        "af-south-1",
        "ap-east-1", "ap-south-1", "ap-south-2",
        "ap-southeast-1", "ap-southeast-2", "ap-southeast-3", "ap-southeast-4",
        "ap-northeast-1", "ap-northeast-2", "ap-northeast-3",
        "ca-central-1", "ca-west-1",
        "eu-central-1", "eu-central-2",
        "eu-west-1", "eu-west-2", "eu-west-3",
        "eu-north-1", "eu-south-1", "eu-south-2",
        "il-central-1",
        "me-central-1", "me-south-1",
        "sa-east-1",
    ];

    /// <summary>Regions where Aurora PostgreSQL branching is available (preview).</summary>
    public static readonly IReadOnlyList<string> AuroraBranching = ["us-east-2", "eu-central-1", "ap-south-1"];

    /// <summary><see cref="AuroraBranching"/> as text, for attribute descriptions.</summary>
    public const string AuroraBranchingText = "us-east-2, eu-central-1 and ap-south-1";
}
