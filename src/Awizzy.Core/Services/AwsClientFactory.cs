using Amazon;
using Amazon.EC2;
using Amazon.RDS;
using Amazon.Runtime;
using Amazon.SimpleSystemsManagement;
using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;

namespace Awizzy.Core.Services;

public class AwsClientFactory : IAwsClientFactory
{
    public IAmazonRDS CreateRdsClient(RoleCredentialSet credentials, string region) =>
        new AmazonRDSClient(ToAwsCredentials(credentials), RegionEndpoint.GetBySystemName(region));

    public IAmazonEC2 CreateEc2Client(RoleCredentialSet credentials, string region) =>
        new AmazonEC2Client(ToAwsCredentials(credentials), RegionEndpoint.GetBySystemName(region));

    public IAmazonSimpleSystemsManagement CreateSsmClient(RoleCredentialSet credentials, string region) =>
        new AmazonSimpleSystemsManagementClient(ToAwsCredentials(credentials), RegionEndpoint.GetBySystemName(region));

    public static AWSCredentials ToAwsCredentials(RoleCredentialSet credentials) =>
        new SessionAWSCredentials(credentials.AccessKeyId, credentials.SecretAccessKey, credentials.SessionToken);
}
