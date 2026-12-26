using System.Formats.Asn1;
using System.Linq;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.System;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Binary;


namespace Lagrange.Core.Message;

internal class MessagePacker(BotContext context)
{
    private readonly List<IMessageEntity> _factory = MessageEntityRegistry.Create();

    public async Task<BotMessage> Parse(
        CommonMessage msg,
        bool isForwarded = false,
        string? forwardOuterResId = null,
        IReadOnlyCollection<string>? forwardFileNames = null)
    {
        var contentHead = msg.ContentHead;
        var routingHead = msg.RoutingHead;

        var (contact, receiver) = isForwarded
            ? ResolveForwarded(contentHead.Type, routingHead)
            : (await ResolveContact(contentHead.Type, routingHead), await ResolveReceiver(contentHead.Type, routingHead));
        var message = new BotMessage(contact, receiver, DateTimeOffset.Now.ToUnixTimeSeconds())
        {
            MessageId = contentHead.MsgUid, 
            Time = contentHead.Time,
            Sequence = contentHead.Sequence,
            ClientSequence = contentHead.ClientSequence,
            Random = contentHead.Random,
            IsForwarded = isForwarded
        };

        if (msg.MessageBody is null)
            return message;

        if (ParsePttRichText(msg.MessageBody.RichText) is { } record)
        {
            message.Entities.Add(record);
        }
        else
        {
            var elems = msg.MessageBody.RichText.Elems;
            foreach (var elem in elems)
            {
                foreach (var factory in _factory)
                {
                    if (factory.Parse(elems, elem) is not { } entity) continue;

                    if (entity is ReplyEntity reply) ParseEntities(reply.Elems, reply.SourceEntities);

                    message.Entities.Add(entity);
                    break;
                }
            }
        }

        if (ParsePrivateFile(msg, contentHead.Type) is { } file)
        {
            message.Entities.Add(file);
        }

        
        
        
        for (int i = 0; i + 1 < message.Entities.Count; i++)
        {
            if (message.Entities[i] is ReplyEntity && message.Entities[i + 1] is MentionEntity)
            {
                message.Entities.RemoveAt(i + 1);
                while (i + 1 < message.Entities.Count &&
                       message.Entities[i + 1] is TextEntity text && string.IsNullOrWhiteSpace(text.Text))
                {
                    message.Entities.RemoveAt(i + 1);
                }
                break;
            }
        }

        if (message.Entities.Any(e => e is MarkdownEntity))
        {
            for (int i = 0; i + 1 < message.Entities.Count; i++)
            {
                if (message.Entities[i] is TextEntity && message.Entities[i + 1] is MarkdownEntity)
                {
                    message.Entities.RemoveAt(i);
                    break;
                }
            }
        }

        while (message.Entities.Count > 1 &&
               message.Entities[^1] is TextEntity trailing && string.IsNullOrWhiteSpace(trailing.Text) &&
               message.Entities[^2] is MentionEntity)
        {
            message.Entities.RemoveAt(message.Entities.Count - 1);
        }

        if (forwardOuterResId is not null && forwardFileNames is { Count: > 0 })
        {
            ResolveForwardedEntities(message.Entities, forwardOuterResId, forwardFileNames);
        }

        await Task.WhenAll(message.Entities.Select(async entity =>
        {
            try
            {
                await entity.Postprocess(context, message);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                context.LogWarning("MessagePacker", "Failed to postprocess {0}", e, entity.GetType().Name);
            }
        }));

        return message;
    }

    private static void ResolveForwardedEntities(
        IEnumerable<IMessageEntity> entities,
        string outerResId,
        IReadOnlyCollection<string> fileNames)
    {
        foreach (var entity in entities)
        {
            switch (entity)
            {
                case MultiMsgEntity multiMsg:
                    multiMsg.ResolveNestedResId(outerResId, fileNames);
                    break;
                case ReplyEntity reply:
                    ResolveForwardedEntities(reply.SourceEntities, outerResId, fileNames);
                    break;
            }
        }
    }

    private void ParseEntities(List<Elem> elems, MessageChain chain)
    {
        foreach (var elem in elems)
        {
            foreach (var factory in _factory)
            {
                if (factory.Parse(elems, elem) is not { } entity) continue;

                if (entity is ReplyEntity reply) ParseEntities(reply.Elems, reply.SourceEntities);

                chain.Add(entity);
                break;
            }
        }
    }

    private static (BotContact Contact, BotContact Receiver) ResolveForwarded(int type, RoutingHead routingHead)
    {
        if (type == 82 && routingHead.Group is { } groupHead)
        {
            long now = DateTimeOffset.Now.ToUnixTimeSeconds();
            var group = new BotGroup(groupHead.GroupCode, groupHead.GroupName, 0, 0, 0, null, null, null);
            return (
                new BotGroupMember(group, routingHead.FromUin, routingHead.FromUid, groupHead.GroupCard, GroupMemberPermission.Member, 0, groupHead.GroupCard, null, now, now, now),
                new BotGroupMember(group, routingHead.ToUin, routingHead.ToUid, string.Empty, GroupMemberPermission.Member, 0, null, null, now, now, now)
            );
        }

        return (
            new BotFriend(routingHead.FromUin, routingHead.CommonC2C?.Name ?? string.Empty, routingHead.FromUid, string.Empty, string.Empty, string.Empty, null!),
            new BotFriend(routingHead.ToUin, string.Empty, routingHead.ToUid, string.Empty, string.Empty, string.Empty, null!)
        );
    }

    private static FileEntity? ParsePrivateFile(CommonMessage msg, int type)
    {
        var file = msg.MessageBody?.RichText.NotOnlineFile;

        
        if (file is null && type == 529 && msg.MessageBody?.MsgContent is { Length: > 0 } content)
        {
            file = ProtoHelper.Deserialize<FileExtra>(content.Span).File;
        }

        if (file is not { FileUuid.Length: > 0 }) return null;

        return new FileEntity
        {
            FileId = file.FileUuid,
            FileName = file.FileName,
            FileSize = (long)file.FileSize,
            FileMd5 = file.FileMd5 is { Length: > 0 } md5 ? Convert.ToHexString(md5) : string.Empty,
            FileHash = file.FileIdCrcMedia,
        };
    }

    private async Task<BotContact> ResolveContact(int type, RoutingHead routingHead)
    {
        switch (type)
        {
            case 166:
            case 529:
            case 208:
                var friend = await context.CacheContext.ResolveFriend(routingHead.FromUin);
                return friend ?? new BotFriend(routingHead.FromUin, routingHead.FromUid, string.Empty, string.Empty, string.Empty, string.Empty, null!);

            case 141:
                return (await context.CacheContext.ResolveStranger(routingHead.FromUid)).CloneWithSource(routingHead.CommonC2C.FromTinyId);
            case 82:
                var items = await context.CacheContext.ResolveMember(routingHead.Group.GroupCode, routingHead.FromUin);
                if (items != null) return items.Value.Item2;

                long now = DateTimeOffset.Now.ToUnixTimeSeconds();
                var dummyGroup = new BotGroup(routingHead.Group.GroupCode, routingHead.Group.GroupName, 0, 0, 0, null, null, null);
                return new BotGroupMember(dummyGroup, routingHead.FromUin, routingHead.FromUid, routingHead.Group.GroupCard, GroupMemberPermission.Member, 0, routingHead.Group.GroupCard, null, now, now, now);

            default:
                if (routingHead.Group != null && routingHead.Group.GroupCode != 0)
                {
                    var mItems = await context.CacheContext.ResolveMember(routingHead.Group.GroupCode, routingHead.FromUin);
                    if (mItems != null) return mItems.Value.Item2;

                    long n = DateTimeOffset.Now.ToUnixTimeSeconds();
                    var dGroup = new BotGroup(routingHead.Group.GroupCode, routingHead.Group.GroupName, 0, 0, 0, null, null, null);
                    return new BotGroupMember(dGroup, routingHead.FromUin, routingHead.FromUid, routingHead.Group.GroupCard, GroupMemberPermission.Member, 0, routingHead.Group.GroupCard, null, n, n, n);
                }

                if (routingHead.FromUin != 0 || !string.IsNullOrEmpty(routingHead.FromUid))
                {
                    var f = await context.CacheContext.ResolveFriend(routingHead.FromUin);
                    return f ?? new BotFriend(routingHead.FromUin, routingHead.FromUid, string.Empty, string.Empty, string.Empty, string.Empty, null!);
                }

                long fallbackNow = DateTimeOffset.Now.ToUnixTimeSeconds();
                return new BotFriend(routingHead.FromUin, routingHead.FromUid, string.Empty, string.Empty, string.Empty, string.Empty, null!);
        }
    }

    private async Task<BotContact> ResolveReceiver(int type, RoutingHead routingHead)
    {
        switch (type)
        {
            case 166:
            case 529:
            case 208:
                var friend = await context.CacheContext.ResolveFriend(routingHead.ToUin);
                if (friend == null)
                {
                    return new BotFriend(routingHead.ToUin, routingHead.ToUid, string.Empty, string.Empty, string.Empty, string.Empty, null!);
                }

                return friend;
            case 141:
                return (await context.CacheContext.ResolveStranger(routingHead.ToUid)).CloneWithSource(routingHead.CommonC2C.FromTinyId);
            case 82:
                var items = await context.CacheContext.ResolveMember(routingHead.Group.GroupCode, routingHead.ToUin);
                if (items == null)
                {
                    long now = DateTimeOffset.Now.ToUnixTimeSeconds();
                    var dummyGroup = new BotGroup(routingHead.Group.GroupCode, routingHead.Group.GroupName, 0, 0, 0, null, null, null);
                    return new BotGroupMember(dummyGroup, routingHead.ToUin, routingHead.ToUid, routingHead.Group.GroupCard, GroupMemberPermission.Member, 0, routingHead.Group.GroupCard, null, now, now, now);
                }

                return items.Value.Item2;
            default:
                if (routingHead.Group != null && routingHead.Group.GroupCode != 0)
                {
                    var mItems = await context.CacheContext.ResolveMember(routingHead.Group.GroupCode, routingHead.ToUin);
                    if (mItems == null)
                    {
                        long n = DateTimeOffset.Now.ToUnixTimeSeconds();
                        var dGroup = new BotGroup(routingHead.Group.GroupCode, routingHead.Group.GroupName, 0, 0, 0, null, null, null);
                        return new BotGroupMember(dGroup, routingHead.ToUin, routingHead.ToUid, routingHead.Group.GroupCard, GroupMemberPermission.Member, 0, routingHead.Group.GroupCard, null, n, n, n);
                    }

                    return mItems.Value.Item2;
                }

                if (routingHead.ToUin != 0 || !string.IsNullOrEmpty(routingHead.ToUid))
                {
                    var f = await context.CacheContext.ResolveFriend(routingHead.ToUin);
                    return f ?? new BotFriend(routingHead.ToUin, routingHead.ToUid, string.Empty, string.Empty, string.Empty, string.Empty, null!);
                }

                return new BotFriend(routingHead.ToUin, routingHead.ToUid, string.Empty, string.Empty, string.Empty, string.Empty, null!);
        }
    }

    public static ReadOnlyMemory<byte> Build(BotMessage message)
    {
        var routingHead = new SendRoutingHead();

        switch (message.Contact)
        {
            case BotFriend:
                routingHead.C2C = new C2C { PeerUin = message.Receiver.Uin, PeerUid = message.Receiver.Uid };
                break;
            case BotStranger:
                throw new NotSupportedException();
        }

        if (message.Receiver is BotGroup group)
        {
            routingHead.Group = new Grp { GroupUin = group.GroupUin };
        }

        var messageBody = new MessageBody();
        foreach (var entity in message.Entities)
        {
            if (entity.Build() is not { } elem) continue;
            messageBody.RichText.Elems.AddRange(elem);
        }

        var proto = new PbSendMsgReq
        {
            RoutingHead = routingHead,
            ContentHead = new SendContentHead
            {
                PkgNum = 1,
                PkgIndex = 0,
                DivSeq = 0,
                AutoReply = 0
            },
            MessageBody = messageBody,
            ClientSequence = message.ClientSequence,
            Random = message.Random,
        };
        return ProtoHelper.Serialize(proto);
    }

    public static ReadOnlyMemory<byte> BuildTrans0X211(BotFriend friend, FileUploadEventReq req, FileUploadEventResp resp, ulong clientSequence, uint random)
    {
        var extra = new FileExtra
        {
            File = new NotOnlineFile
            {
                FileType = 0,
                FileUuid = resp.FileId,
                FileMd5 = req.File10MMd5,
                FileName = req.FileName,
                FileSize = (ulong)req.FileStream.Length,
                SubCmd = 1,
                DangerLevel = 0,
                ExpireTime = (uint)DateTimeOffset.Now.AddDays(7).ToUnixTimeSeconds(),
                FileIdCrcMedia = resp.CrcMedia
            }
        };

        var proto = new PbSendMsgReq
        {
            RoutingHead = new SendRoutingHead
            {
                Trans0X211 = new Trans0X211
                {
                    ToUin = friend.Uin,
                    CcCmd = 4,
                    Uid = friend.Uid
                }
            },
            ContentHead = new SendContentHead
            {
                PkgNum = 1,
                PkgIndex = 0,
                DivSeq = 0,
                AutoReply = 0
            },
            MessageBody = new MessageBody
            {
                MsgContent = ProtoHelper.Serialize(extra)
            },
            ClientSequence = clientSequence,
            Random = random
        };
        return ProtoHelper.Serialize(proto);
    }

    public Task<CommonMessage> BuildFake(BotMessage msg, BotContact? forwardReceiver = null)
    {
        var proto = new CommonMessage
        {
            RoutingHead = msg.Contact switch
            {
                BotGroupMember member => new RoutingHead
                {
                    Group = new CommonGroup
                    {
                        GroupCode = member.Group.GroupUin,
                        GroupCard = member.MemberCard ?? member.Uin.ToString(),
                        GroupCardType = 2
                    }
                },
                BotFriend friend => new RoutingHead { CommonC2C = new CommonC2C { Name = friend.Nickname } },
                BotStranger stranger => new RoutingHead { CommonC2C = new CommonC2C { Name = stranger.Nickname } },
                _ => throw new ArgumentOutOfRangeException(nameof(msg.Contact))
            },
            ContentHead = new ContentHead
            {
                Type = msg.Contact switch
                {
                    BotGroupMember => 82,
                    BotFriend => 166,
                    BotStranger => 141,
                    _ => throw new ArgumentOutOfRangeException(nameof(msg.Contact))
                },
                Random = msg.Random,
                Sequence = msg.Sequence,
                Time = msg.Time,
                ClientSequence = msg.ClientSequence,
                MsgUid = msg.MessageId,
            },
            MessageBody = new MessageBody { RichText = new RichText { Elems = [] } }
        };

        proto.RoutingHead.FromUin = msg.Contact.Uin;
        proto.RoutingHead.FromUid = context.CacheContext.ResolveCachedUid(msg.Contact.Uin) ?? "";
        if (msg.Receiver is BotFriend f)
        {
            proto.RoutingHead.ToUin = f.Uin;
            proto.RoutingHead.ToUid = context.CacheContext.ResolveCachedUid(f.Uin) ?? "";
        }

        foreach (var entity in msg.Entities)
        {
            if (entity.Build() is not { } elem) continue;
            proto.MessageBody.RichText.Elems.AddRange(elem);
        }

        if (forwardReceiver is not null)
        {
            ApplyForwardNode(proto, msg, forwardReceiver);
        }

        return Task.FromResult(proto);
    }

    private void ApplyForwardNode(CommonMessage proto, BotMessage msg, BotContact receiver)
    {
        bool isGroup = receiver is BotGroup;
        long senderUin = msg.Contact.Uin;
        string senderName = msg.Contact.Nickname;
        string fromUid = msg.Contact.Uid;
        if (string.IsNullOrEmpty(fromUid))
        {
            fromUid = context.CacheContext.ResolveCachedUid(senderUin) ?? string.Empty;
        }

        proto.RoutingHead.FromUin = 0;
        proto.RoutingHead.FromUid = fromUid;
        proto.RoutingHead.ToUin = 0;
        proto.RoutingHead.ToUid = isGroup ? string.Empty : context.Keystore.Uid ?? string.Empty;
        proto.RoutingHead.CommonC2C = isGroup ? null! : new CommonC2C { Name = senderName };
        proto.RoutingHead.Group = isGroup
            ? new CommonGroup
            {
                GroupCode = receiver.Uin,
                GroupCard = senderName,
                GroupCardType = 2
            }
            : null!;

        proto.ContentHead.Type = isGroup ? 82 : 166;
        proto.ContentHead.Random = msg.Random != 0 ? msg.Random : (uint)Random.Shared.Next();
        proto.ContentHead.Sequence = msg.Sequence != 0 ? msg.Sequence : (ulong)Random.Shared.Next(1000000, 9999999);
        proto.ContentHead.ClientSequence = proto.ContentHead.Sequence;
        proto.ContentHead.Time = msg.Time != 0 ? msg.Time : DateTimeOffset.Now.ToUnixTimeSeconds();
        proto.ContentHead.MsgUid = msg.MessageId != 0 ? msg.MessageId : (ulong)Random.Shared.NextInt64(1000000000000, 9999999999999);
        proto.ContentHead.PkgNum = 1;
        proto.ContentHead.PkgIndex = 0;
        proto.ContentHead.DivSeq = 0;
        proto.ContentHead.ForwardExt = ResolveForwardExt(fromUid, senderUin);
    }

    private static ForwardHead ResolveForwardExt(string fromUid, long senderUin)
    {
        if (!string.IsNullOrEmpty(fromUid) || senderUin <= 0) return new ForwardHead();

        return new ForwardHead
        {
            Field3 = 2,
            Avatar = $"https://q.qlogo.cn/headimg_dl?dst_uin={senderUin}&spec=640&img_type=jpg"
        };
    }

    private RecordEntity? ParsePttRichText(RichText richText)
    {
        if (richText.Ptt is not { } ptt) return null;

        var kv = new BinaryPacket(stackalloc byte[100]);
        kv.Write("filetype", Prefix.Int32 | Prefix.LengthOnly);
        kv.Write("0", Prefix.Int32 | Prefix.LengthOnly);
        kv.Write("codec", Prefix.Int32 | Prefix.LengthOnly);
        kv.Write("1", Prefix.Int32 | Prefix.LengthOnly);

        Span<byte> innerSpan = stackalloc byte[200];
        Span<byte> outerSpan = stackalloc byte[300];

        var inner = new AsnWriter(AsnEncodingRules.DER);
        inner.PushSequence();
        inner.WriteInteger(1);
        inner.WriteInteger(0);
        inner.WriteInteger((int)(context.BotUin < 0x8000_0000 ? context.BotUin : context.BotUin - 0x1_0000_0000));
        inner.WriteOctetString(ptt.GroupFileKey ?? ptt.FileUuid ?? ReadOnlySpan<byte>.Empty);
        inner.WriteInteger(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        inner.WriteOctetString(kv.CreateReadOnlySpan());
        inner.PopSequence();
        inner.TryEncode(innerSpan, out int length);

        var outer = new AsnWriter(AsnEncodingRules.DER);
        outer.PushSequence();
        outer.WriteInteger(1); 
        outer.WriteOctetString(innerSpan[..length]); 
        outer.WriteOctetString(ReadOnlySpan<byte>.Empty);   
        outer.PopSequence();

        outer.TryEncode(outerSpan, out length);

        return new RecordEntity
        {
            FileUrl = $"https://grouptalk.c2c.qq.com/?ver=2&rkey={Convert.ToHexString(outerSpan[..length])}&voice_codec=1&filetype=0",
            FileName = ptt.FileName,
            FileSize = ptt.FileSize,
            FileMd5 = Convert.ToHexString(ptt.FileMd5 ?? [])
        };
    }
}
