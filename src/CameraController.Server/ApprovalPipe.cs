using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace CameraController.Server;

// The browser and the Tailscale proxy can both arrive over loopback.
// Reserve approval for an interactive Windows user, outside HTTP entirely.
sealed class ApprovalPipe(Pairing pairing, ILogger<ApprovalPipe> logger, int? simulationPort) : BackgroundService
{
    NamedPipeServerStream Open()
    {
        const PipeOptions options = PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance;
        if (simulationPort != null)
            return new($"CameraController.Simulation.{simulationPort}", PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, options | PipeOptions.CurrentUserOnly);

        var acl = new PipeSecurity();
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        using var service = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new PipeAccessRule(service.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create("CameraController.Pair", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, options, 256, 256, acl);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var pipe = Open();
                while (!stopping.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(stopping);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    timeout.CancelAfter(3000);
                    try
                    {
                        var digits = new byte[6];
                        await pipe.ReadExactlyAsync(digits, timeout.Token);
                        bool owner = digits[0] == (byte)'!';
                        if (owner)
                        {
                            Array.Copy(digits, 1, digits, 0, 5);
                            await pipe.ReadExactlyAsync(digits.AsMemory(5), timeout.Token);
                        }
                        bool approved = pairing.Approve(Encoding.ASCII.GetString(digits), owner);
                        await pipe.WriteAsync(new byte[] { approved ? (byte)1 : (byte)0 }, timeout.Token);
                        // Disconnect discards unread pipe data. Give the client time
                        // to read the result and close its end, bounded by the timeout.
                        _ = await pipe.ReadAsync(digits.AsMemory(0, 1), timeout.Token);
                    }
                    catch (IOException) { } // Client closed before completing the exchange.
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { }
                    finally { pipe.Disconnect(); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "Local pairing unavailable, retrying");
                await Task.Delay(5000, stopping);
            }
        }
    }
}
