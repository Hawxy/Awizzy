using System.Net.Sockets;
using Awizzy.Core.Abstractions;

namespace Awizzy.Core.Services.Branching;

public class TcpProbe : ITcpProbe
{
    public async Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException
                                   || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return false;
        }
    }
}
