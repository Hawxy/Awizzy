using Amazon.EC2;
using Amazon.RDS;
using Amazon.SimpleSystemsManagement;
using Awizzy.Core.Models;

namespace Awizzy.Core.Abstractions;

/// <summary>Creates AWS service clients authenticated with a session's role credentials.</summary>
public interface IAwsClientFactory
{
    IAmazonRDS CreateRdsClient(RoleCredentialSet credentials, string region);
    IAmazonEC2 CreateEc2Client(RoleCredentialSet credentials, string region);
    IAmazonSimpleSystemsManagement CreateSsmClient(RoleCredentialSet credentials, string region);
}
