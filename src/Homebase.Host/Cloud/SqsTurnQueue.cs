using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Homebase.Core;
using Homebase.Host.Assistant;

namespace Homebase.Host.Cloud;

/// <summary>
/// The cloud's turn queue: one SQS message per turn, read by the turn worker Lambda (<c>HOMEBASE_ROLE=turns</c>,
/// batch size 1). The queue sends a message at most once to the worker (a dead-letter queue with
/// <c>maxReceiveCount</c> 1), so a turn whose worker died isn't run twice and its tools aren't applied twice; the sweep
/// marks it failed.
/// </summary>
public sealed class SqsTurnQueue(IAmazonSQS sqs, CloudSettings settings) : ITurnQueue
{
    private readonly string _url = CloudSettings.Required(settings.TurnQueueUrl, "Cloud:TurnQueueUrl");

    public async ValueTask EnqueueAsync(TurnJob job, CancellationToken ct = default) =>
        await sqs.SendMessageAsync(new SendMessageRequest(_url, JsonSerializer.Serialize(job, Json.Web)), ct);

    public static TurnJob Parse(string body) =>
        JsonSerializer.Deserialize<TurnJob>(body, Json.Web) ?? throw new InvalidOperationException("Empty turn message.");
}
