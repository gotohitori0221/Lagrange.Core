using System.IO.Compression;
using Lagrange.Core.Common;
using Lagrange.Core.Exceptions;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message;
using Lagrange.Core.Services;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Extension;

namespace Lagrange.Core.Internal.Services.Message;

[EventSubscribe<LongMsgRecvEventReq>(Protocols.All)]
[Service("trpc.group.long_msg_interface.MsgService.SsoRecvLongMsg")]
internal class LongMsgRecvService : BaseService<LongMsgRecvEventReq, LongMsgRecvEventResp>
{
    protected override ValueTask<ReadOnlyMemory<byte>> Build(LongMsgRecvEventReq input, BotContext context)
    {
        var packet = new LongMsgInterfaceReq
        {
            RecvReq = new LongMsgRecvReq
            {
                PeerInfo = new LongMsgPeerInfo { PeerUid = context.Keystore.Uid },
                ResId = input.ResId,
                MsgType = input.IsGroup ? 3u : 1u, 
            },
            Attr = new LongMsgAttr
            {
                SubCmd = 2u, 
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
        
        return ValueTask.FromResult(ProtoHelper.Serialize(packet));
    }

    protected override async ValueTask<LongMsgRecvEventResp> Parse(ReadOnlyMemory<byte> input, BotContext context)
    {
        var rsp = ProtoHelper.Deserialize<LongMsgInterfaceRsp>(input.Span);
        if (rsp.RecvRsp is null || rsp.RecvRsp.Payload is not { Length: > 0 })
        {
            throw new OperationException(-1, "Failed to fetch forward message content: empty payload");
        }

        await using var src = new MemoryStream(rsp.RecvRsp.Payload);
        await using var dest = new MemoryStream();
        await using var gzip = new GZipStream(src, CompressionMode.Decompress);
        await gzip.CopyToAsync(dest);
        var decompressedContent = dest.ToArray();

        var content = ProtoHelper.Deserialize<PbMultiMsgTransmit>(decompressedContent.AsSpan());

        var items = new Dictionary<string, List<CommonMessage>>(StringComparer.Ordinal);
        if (content.Items is { } rawItems)
        {
            foreach (var item in rawItems)
            {
                if (string.IsNullOrEmpty(item.FileName) || item.Buffer?.Msg is not { } messages) continue;
                items[item.FileName] = messages;
            }
        }

        if (!items.ContainsKey(LongMsgResId.RootFileName) && content.Messages is { Count: > 0 } rootMessages)
        {
            items[LongMsgResId.RootFileName] = rootMessages;
        }

        return new LongMsgRecvEventResp(items);
    }
}