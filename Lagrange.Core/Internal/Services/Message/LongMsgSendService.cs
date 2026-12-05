using System.IO.Compression;
using Lagrange.Core.Common;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Services.Message;

[EventSubscribe<LongMsgSendEventReq>(Protocols.All)]
[Service("trpc.group.long_msg_interface.MsgService.SsoSendLongMsg")]
internal class LongMsgSendService : BaseService<LongMsgSendEventReq, LongMsgSendEventResp>
{
    protected override async ValueTask<ReadOnlyMemory<byte>> Build(LongMsgSendEventReq input, BotContext context)
    {
        var logic = context.EventContext.GetLogic<MessagingLogic>();
        var nestedItems = input.InlineNestedForwards
            ? new Dictionary<string, List<CommonMessage>>(StringComparer.Ordinal)
            : null;

        var messages = new List<CommonMessage>(input.Messages.Count);

        foreach (var msg in input.Messages)
        {
            if (nestedItems is not null)
            {
                await CollectNestedForwards(logic, msg.Entities, nestedItems, input.Receiver, context);
            }

            var fakeMsg = await logic.BuildFake(msg, input.Receiver);
            messages.Add(fakeMsg);
        }

        var items = new List<PbMultiMsgItem>(1 + (nestedItems?.Count ?? 0))
        {
            new() { FileName = LongMsgResId.RootFileName, Buffer = new PbMultiMsgNew { Msg = messages } }
        };

        if (nestedItems is not null)
        {
            foreach (var (fileName, nestedMessages) in nestedItems)
            {
                items.Add(new PbMultiMsgItem { FileName = fileName, Buffer = new PbMultiMsgNew { Msg = nestedMessages } });
            }
        }

        var content = new PbMultiMsgTransmit { Items = items };
        
        await using var dest = new MemoryStream();
        await using var gzip = new GZipStream(dest, CompressionMode.Compress);
        gzip.Write(ProtoHelper.Serialize(content).Span);
        gzip.Close();
        var compressedContent = dest.ToArray();
        
        var longMsg = new LongMsgInterfaceReq
        {
            SendReq = new LongMsgSendReq
            {
                MsgType = input.Receiver is not BotGroup ? 1u : 3u, 
                PeerInfo = new LongMsgPeerInfo { PeerUid = input.Receiver.Uid },
                GroupUin = input.Receiver is BotGroup group ? group.Uin : 0,
                Payload = compressedContent
            },
            Attr = new LongMsgAttr
            {
                SubCmd = context.Config.Protocol.IsAndroid() ? 3u : 4u, 
                ClientType = context.Config.Protocol switch
                {
                    Protocols.Windows or Protocols.MacOs or Protocols.Linux => 1u,
                    Protocols.AndroidPhone => 2u,
                    
                    
                    Protocols.AndroidPad => 5u,
                    _ => 0u
                },
                Platform = context.Config.Protocol switch
                {
                    Protocols.Windows => 3u,
                    Protocols.Linux => 6u,
                    Protocols.MacOs => 7u,
                    
                    Protocols.AndroidPad or Protocols.AndroidPhone => 9u,
                    _ => 0u
                },
                ProxyType = 0
            }
        };
        
        return ProtoHelper.Serialize(longMsg);
    }

    private static async Task CollectNestedForwards(
        MessagingLogic logic,
        IEnumerable<IMessageEntity> entities,
        Dictionary<string, List<CommonMessage>> sink,
        BotContact receiver,
        BotContext context)
    {
        foreach (var entity in entities)
        {
            switch (entity)
            {
                case MultiMsgEntity multiMsg:
                {
                    if (multiMsg.Messages.Count == 0 && !string.IsNullOrEmpty(multiMsg.ResId))
                    {
                        var fetched = await TryFetchForwardedMessages(logic, multiMsg.ResId, receiver is BotGroup);
                        if (fetched is { Count: > 0 }) multiMsg.Messages.AddRange(fetched);
                    }

                    if (multiMsg.Messages.Count == 0) break;

                    await CollectNestedForwards(
                        logic,
                        multiMsg.Messages.SelectMany(x => x.Entities),
                        sink,
                        receiver,
                        context);

                    var fileName = Guid.NewGuid().ToString();
                    var nestedMessages = new List<CommonMessage>(multiMsg.Messages.Count);
                    foreach (var message in multiMsg.Messages)
                    {
                        nestedMessages.Add(await logic.BuildFake(message, receiver));
                    }

                    sink[fileName] = nestedMessages;
                    multiMsg.OutgoingFileName = fileName;

                    var (outerResId, _) = LongMsgResId.Decode(multiMsg.ResId ?? string.Empty);
                    if (string.IsNullOrEmpty(multiMsg.ResId) || outerResId != multiMsg.ResId)
                    {
                        var result = await context.EventContext.SendEvent<LongMsgSendEventResp>(
                            new LongMsgSendEventReq(receiver, multiMsg.Messages));
                        multiMsg.ResId = result.ResId;
                    }

                    break;
                }
                case ReplyEntity reply:
                    await CollectNestedForwards(logic, reply.SourceEntities, sink, receiver, context);
                    break;
            }
        }
    }

    private static async Task<List<BotMessage>?> TryFetchForwardedMessages(MessagingLogic logic, string resId, bool isGroup)
    {
        try
        {
            return await logic.GetForwardedMessages(resId, isGroup);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            try
            {
                return await logic.GetForwardedMessages(resId, !isGroup);
            }
            catch (Exception inner) when (inner is not OperationCanceledException)
            {
                return null;
            }
        }
    }

    protected override ValueTask<LongMsgSendEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var rsp = ProtoHelper.Deserialize<LongMsgInterfaceRsp>(input.Span);
        return ValueTask.FromResult(new LongMsgSendEventResp(rsp.SendRsp.ResId));
    }
}