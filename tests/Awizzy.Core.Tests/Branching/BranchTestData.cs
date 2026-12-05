using Amazon.RDS;
using Amazon.RDS.Model;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using Awizzy.Core.Services;
using NSubstitute;

namespace Awizzy.Core.Tests.Branching;

internal static class BranchTestData
{
    public const string Region = "us-east-2";
    public const string Cluster = "orders-db";

    public static readonly RoleCredentialSet Credentials = new(
        "AKIAEXAMPLE", "secret", "session/token+=",
        new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero));

    public static (Workspace Workspace, WorkspaceState State, AwsSession Session) CreateWorkspace() =>
        CreateWorkspace(out _);

    public static (Workspace Workspace, WorkspaceState State, AwsSession Session) CreateWorkspace(
        out IWorkspaceRepository repository)
    {
        var workspace = new Workspace();
        var session = new AwsSession
        {
            IntegrationId = Guid.NewGuid(),
            AccountId = "111111111111",
            AccountName = "prod",
            RoleName = "Developer",
            Region = Region,
            ProfileName = "prod",
        };
        workspace.Sessions.Add(session);
        repository = Substitute.For<IWorkspaceRepository>();
        repository.Load().Returns(workspace);
        return (workspace, new WorkspaceState(repository), session);
    }

    public static Branch Branch(
        string name, bool createdByAwizzy = true, string status = "available", Guid? owner = null) => new()
    {
        BranchName = name,
        BranchArn = $"arn:aws:rds:{Region}:111111111111:branch:cluster-ABC/br-{name}",
        RootArn = $"arn:aws:rds:{Region}:111111111111:cluster:{Cluster}",
        SourceArn = $"arn:aws:rds:{Region}:111111111111:cluster:{Cluster}",
        Status = new BranchStatus(status),
        Endpoint = $"{name}.branch-abc.{Region}.rds.amazonaws.com",
        Port = 5432,
        DBSubnetGroup = "db-private",
        IAMDatabaseAuthenticationEnabled = true,
        BranchCreateTime = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc),
        BranchExpiryTime = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc),
        TagList =
        [
            .. createdByAwizzy
                ? [new Tag { Key = AuroraBranchService.CreatedByTagKey, Value = AuroraBranchService.CreatedByTagValue }]
                : Array.Empty<Tag>(),
            .. owner is { } id
                ? [new Tag { Key = AuroraBranchService.OwnerTagKey, Value = id.ToString() }]
                : Array.Empty<Tag>(),
        ],
    };

    public static AuroraBranch Model(
        string name, bool createdByAwizzy = true, string status = "available", Guid? owner = null) =>
        AuroraBranchService.ToModel(Branch(name, createdByAwizzy, status, owner));

    public static void ReturnsBranch(IAmazonRDS rds, params Branch[] branches) =>
        rds.DescribeBranchesAsync(Arg.Any<DescribeBranchesRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DescribeBranchesResponse { Branches = [.. branches] });
}
