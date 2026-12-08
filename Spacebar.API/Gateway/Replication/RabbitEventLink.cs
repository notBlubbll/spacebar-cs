// SPDX-License-Identifier: AGPL-3.0-or-later
// AMQP 0-9-1: fb69198a src/util/util/ipc/{writer/RabbitMqSingleWriter,listener/RabbitMqSingleListener}.ts.
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Spacebar.Server;

internal sealed class RabbitEventLink(Uri broker, Func<ReadOnlyMemory<byte>,CancellationToken,Task> receive) : IGatewayEventLink
{
    private const string Exchange = "-";
    private readonly TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource lifetime = new();
    private IConnection? connection;
    private IChannel? writer;
    private IChannel? reader;
    public Task Lost => lost.Task;

    public async Task Open(CancellationToken ct)
    {
        var factory = new ConnectionFactory { Uri = broker, AutomaticRecoveryEnabled = false, ConsumerDispatchConcurrency = 1,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(10), RequestedHeartbeat = TimeSpan.FromSeconds(15), MaxInboundMessageBodySize = ReplicationEnvelope.MaxBytes };
        connection = await factory.CreateConnectionAsync(ct);
        connection.ConnectionShutdownAsync += OnShutdown;
        writer = await connection.CreateChannelAsync(new CreateChannelOptions(true,true),ct);
        reader = await connection.CreateChannelAsync(cancellationToken:ct);
        writer.ChannelShutdownAsync += OnShutdown;
        reader.ChannelShutdownAsync += OnShutdown;
        await writer.ExchangeDeclareAsync(Exchange, ExchangeType.Fanout, durable:false, autoDelete:false, cancellationToken:ct);
        // A shared queue would load-balance events across hosts rather than deliver them to each host with local sockets.
        var queue = await reader.QueueDeclareAsync("",durable:false,exclusive:true,autoDelete:true,
            arguments:new Dictionary<string,object?> { ["x-max-length-bytes"] = 16*1024*1024, ["x-overflow"] = "reject-publish" },cancellationToken:ct);
        await reader.QueueBindAsync(queue.QueueName, Exchange, "", cancellationToken:ct);
        await reader.BasicQosAsync(0,32,false,ct);
        var consumer = new AsyncEventingBasicConsumer(reader);
        consumer.ReceivedAsync += async (_, args) =>
        {
            try
            {
                await receive(args.Body,lifetime.Token);
                await reader.BasicAckAsync(args.DeliveryTag,false,lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch { lost.TrySetResult(); }
        };
        consumer.UnregisteredAsync += (_,_) => { lost.TrySetResult(); return Task.CompletedTask; };
        await reader.BasicConsumeAsync(queue.QueueName,autoAck:false,consumer:consumer,cancellationToken:ct);
    }

    private Task OnShutdown(object sender, ShutdownEventArgs args) { lost.TrySetResult(); return Task.CompletedTask; }

    public async Task Publish(byte[] bytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await writer!.BasicPublishAsync(Exchange,"",false,new BasicProperties { ContentType = "application/json" },bytes,timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try { if (reader != null) await reader.DisposeAsync(); }
        finally
        {
            try { if (writer != null) await writer.DisposeAsync(); }
            finally { if (connection != null) await connection.DisposeAsync(); lifetime.Dispose(); }
        }
    }
}
