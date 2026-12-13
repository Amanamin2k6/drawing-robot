using System.Buffers.Binary;
using System.IO.Pipes;

namespace ServoCalibration;

internal sealed class CameraShare : IDisposable
{
    private const string PipeName = "DrawingRobot.CameraViews";
    private static readonly TimeSpan MaximumFrameAge = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;
    private Frame? latest;

    public CameraShare()
    {
        var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        listener = ListenAsync(pipe, stop.Token);
    }

    public void Publish(byte[] jpeg) => Volatile.Write(ref latest, new Frame(jpeg, Environment.TickCount64));

    public void Clear() => Volatile.Write(ref latest, null);

    private async Task ListenAsync(NamedPipeServerStream pipe, CancellationToken closing)
    {
        using (pipe)
        {
            var header = new byte[sizeof(int)];
            var acknowledgment = new byte[1];
            while (!closing.IsCancellationRequested)
            {
                bool connected = false;
                try
                {
                    await pipe.WaitForConnectionAsync(closing).ConfigureAwait(false);
                    connected = true;
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(closing);
                    request.CancelAfter(TimeSpan.FromSeconds(2));

                    var frame = Volatile.Read(ref latest);
                    var jpeg = frame != null && Environment.TickCount64 - frame.Tick <= MaximumFrameAge.TotalMilliseconds
                        ? frame.Jpeg : Array.Empty<byte>();
                    BinaryPrimitives.WriteInt32LittleEndian(header, jpeg.Length);
                    await pipe.WriteAsync(header, request.Token).ConfigureAwait(false);
                    await pipe.WriteAsync(jpeg, request.Token).ConfigureAwait(false);
                    // The client acknowledges the complete frame before the pipe is reused.
                    await pipe.ReadAsync(acknowledgment, request.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                finally
                {
                    if (connected) pipe.Disconnect();
                }
            }
        }
    }

    public void Dispose()
    {
        Clear();
        stop.Cancel();
        listener.GetAwaiter().GetResult();
        stop.Dispose();
    }

    private sealed record Frame(byte[] Jpeg, long Tick);
}
