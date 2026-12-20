using System.Threading.Channels;
using Docker.DotNet.Models;
using Microsoft.Extensions.Logging;

namespace NpmDockerSync.Services;

// Progress<T> dispatches callbacks independently. A fast restart could therefore
// check the old label hash while the previous route deletion was still in flight.
internal sealed class ContainerEventQueue : IProgress<Message>
{
    private readonly Channel<Message> _events = Channel.CreateUnbounded<Message>(
        new UnboundedChannelOptions { SingleReader = true });

    public void Report(Message message)
    {
        if (message.Type == "container" && message.Action is "start" or "update" or "stop" or "die" or "destroy")
            _events.Writer.TryWrite(message);
    }

    public void Complete() => _events.Writer.TryComplete();

    public async Task ProcessAsync(Func<Message, CancellationToken, Task> handle,
        ILogger logger, CancellationToken cancellationToken)
    {
        await foreach (var message in _events.Reader.ReadAllAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await handle(message, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Error handling Docker event: {Action} for {ID}",
                    message.Action, message.Actor?.ID);
            }
        }
    }
}
