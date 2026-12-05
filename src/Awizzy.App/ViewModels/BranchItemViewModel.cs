using Awizzy.Core.Abstractions;
using Awizzy.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Awizzy.App.ViewModels;

public partial class BranchItemViewModel(AuroraBranch branch, Guid installationId, TimeProvider time)
    : ObservableObject
{
    public AuroraBranch Branch { get; } = branch;

    public string Name => Branch.Name;
    public string Cluster => Branch.ClusterIdentifier;
    public string Arn => Branch.Arn;
    public string Status => Branch.Status;
    public string? Endpoint => Branch.Endpoint;

    public BranchOwnership Ownership { get; } = branch.OwnershipFor(installationId);

    public bool IsMine => Ownership == BranchOwnership.Mine;

    public string OwnerText => Ownership switch
    {
        BranchOwnership.Mine => "Yours",
        BranchOwnership.OtherAwizzy => "Another Awizzy",
        _ => "Not Awizzy",
    };

    public string OwnerTip => Ownership switch
    {
        BranchOwnership.Mine => "Created by this Awizzy install; you can delete it here.",
        BranchOwnership.OtherAwizzy => "Created by someone else's Awizzy; only they can delete it.",
        _ => "Created outside Awizzy; manage it in the AWS console or CLI.",
    };

    public bool CanConnect => Branch.IsAvailable;
    public bool CanDelete => IsMine && !Branch.IsGone;

    public string ExpiresText
    {
        get
        {
            if (Branch.ExpiresAt is not { } expiry)
                return "No expiry";
            var remaining = expiry - time.GetUtcNow();
            return remaining <= TimeSpan.Zero ? "Expired" : $"in {RelativeTime.Format(remaining)}";
        }
    }

    public string ExpiresTip => Branch.ExpiresAt is { } expiry
        ? $"Deleted automatically at {expiry.ToLocalTime():g}"
        : "Expires with its source branch";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTunnel), nameof(TunnelText))]
    private BranchTunnelInfo? _tunnel;

    public bool HasTunnel => Tunnel is not null;

    public string TunnelText => Tunnel is { } t
        ? $"Tunnel open on 127.0.0.1:{t.LocalPort} via {t.BastionInstanceId}"
        : string.Empty;
}
