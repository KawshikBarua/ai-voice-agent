using System.Threading.Channels;
using AiReceptionist.Api.Domain;

namespace AiReceptionist.Api.Services.Interface;

/// <summary>Hands finished request log entries from the request pipeline to the background writer.</summary>
public interface IRequestLogQueue
{
    /// <summary>Never waits. False when the queue is full, in which case the entry is dropped and counted.</summary>
    bool TryEnqueue(ApiRequestLog entry);

    ChannelReader<ApiRequestLog> Reader { get; }

    /// <summary>Entries dropped since the last call, resetting the count.</summary>
    long TakeDroppedCount();
}
