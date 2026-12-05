using System.Threading.Channels;
using AiReceptionist.Api.Common;
using AiReceptionist.Api.Domain;
using AiReceptionist.Api.Services.Interface;
using Microsoft.Extensions.Options;

namespace AiReceptionist.Api.Services;

/// <summary>A bounded in-memory queue. Bounded so a database outage costs log entries, not the
/// server's memory.</summary>
public class RequestLogQueue : IRequestLogQueue
{
    private readonly Channel<ApiRequestLog> _channel;
    private long _dropped;

    public RequestLogQueue(IOptions<RequestLoggingOptions> options)
    {
        // Wait mode with TryWrite: TryWrite returns false when full instead of blocking, which is what
        // lets a drop be counted. (DropWrite mode would report success for a dropped entry.)
        _channel = Channel.CreateBounded<ApiRequestLog>(new BoundedChannelOptions(Math.Max(100, options.Value.QueueCapacity))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public ChannelReader<ApiRequestLog> Reader => _channel.Reader;

    public bool TryEnqueue(ApiRequestLog entry)
    {
        if (_channel.Writer.TryWrite(entry)) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    public long TakeDroppedCount() => Interlocked.Exchange(ref _dropped, 0);
}
