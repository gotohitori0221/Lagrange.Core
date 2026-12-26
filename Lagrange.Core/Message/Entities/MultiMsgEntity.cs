using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using Lagrange.Core.Common.Entity;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Logic;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Internal.Packets.Service;
using Lagrange.Core.Utility;
using Lagrange.Core.Utility.Compression;

namespace Lagrange.Core.Message.Entities;

public class MultiMsgEntity(string? resId) : IMessageEntity
{
    public List<BotMessage> Messages { get; } = [];
    
    public string? ResId { get; internal set; } = resId;

    internal string? OutgoingFileName { get; set; }

    internal string? FileName { get; set; }

    internal string? Uniseq { get; set; }
    
    public string? Title { get; private set; }

    public IReadOnlyList<string>? Preview { get; private set; }

    public string? Summary { get; private set; }

    public string? Prompt { get; private set; }
    
    public MultiMsgEntity(List<BotMessage> messages, string? title = null, IReadOnlyList<string>? preview = null, string? summary = null, string? prompt = null) : this(default(string))
    {
        Messages = messages;
        Title = title;
        Preview = preview;
        Summary = summary;
        Prompt = prompt;
    }
    
    public MultiMsgEntity() : this(default(string)) { }

    private MultiMsgEntity(string? resId, string? title, IReadOnlyList<string>? preview, string? summary) : this(resId)
    {
        Title = title;
        Preview = preview;
        Summary = summary;
    }

    public async Task Preprocess(BotContext context, BotMessage message)
    {
        if (string.IsNullOrEmpty(ResId))
        {
            var result = await context.EventContext.SendEvent<LongMsgSendEventResp>(new LongMsgSendEventReq(message.Receiver, Messages, true));
            ResId = result.ResId;

        }
    }
    
    public async Task Postprocess(BotContext context, BotMessage message)
    {
        if (string.IsNullOrEmpty(ResId) || message.IsForwarded) return;

        try
        {
            bool isGroup = message.Contact is BotGroupMember;
            var messages = await context.EventContext.GetLogic<MessagingLogic>().GetForwardedMessages(ResId, isGroup);
            Messages.Clear();
            Messages.AddRange(messages);
        }
        catch (Exception e)
        {
            context.LogWarning("MultiMsgEntity", $"Failed to fetch forward messages (resId: {ResId}): {e.Message}");
        }
    }
    
    string IMessageEntity.ToPreviewString() => "[聊天记录]";

    Elem[] IMessageEntity.Build()
    {
        if (string.IsNullOrEmpty(ResId)) return [];

        var (outerResId, fileName) = LongMsgResId.Decode(ResId);
        int count = Math.Clamp(Messages.Count, 0, 4);
        string guid = OutgoingFileName ?? (outerResId == ResId ? Guid.NewGuid().ToString() : fileName);
        var extra = new JsonObject { { "filename", guid }, { "tsum", count } };

        JsonArray news;
        if (Preview is { Count: > 0 })
        {
            news = new JsonArray(Preview.Take(4).Select(x => (JsonNode)new JsonObject { { "text", x } }).ToArray());
        }
        else
        {
            news = new JsonArray(Messages[..count].Select(x => (JsonNode)new JsonObject { { "text", $"{x.Contact.Nickname}: {string.Join(' ', x.Entities.Select(e => e.ToPreviewString()))}" } }).ToArray());
        }

        string source = !string.IsNullOrEmpty(Title) ? Title : "聊天记录";
        string sum = !string.IsNullOrEmpty(Summary) ? Summary : $"查看{count}条转发消息";
        string prompt = !string.IsNullOrEmpty(Prompt) ? Prompt : "[聊天记录]";

        var detail = new JsonObject
        {
            { "news", news },
            { "resid", outerResId },
            { "source", source },
            { "summary", sum },
            { "uniseq", guid }
        };

        var lightApp = new LightApp
        {
            App = "com.tencent.multimsg",
            Config = new Config
            {
                Autosize = 1,
                Forward = 1,
                Round = 1,
                Type = "normal",
                Width = 300
            },
            Meta = new JsonObject { { "detail", detail } },
            Desc = prompt,
            Extra = JsonHelper.Serialize(extra),
            Prompt = prompt,
            Ver = "0.0.0.5",
            View = "contact"
        };
        
        var data = JsonHelper.SerializeToUtf8Bytes(lightApp).Span;
        using var dest = new MemoryStream();
        dest.WriteByte(0x01);
        using var zlib = new ZLibStream(dest, CompressionLevel.Optimal, true);
        zlib.Write(data);
        zlib.Close();

        return [new Elem { LightAppElem = new LightAppElem { BytesData = dest.ToArray() } }];
    }

    IMessageEntity? IMessageEntity.Parse(List<Elem> elements, Elem target)
    {
        if (target.LightAppElem is { } lightAppElem)
        {
            try
            {
                var payload = ZCompression.ZDecompressPrefixed(lightAppElem.BytesData.Span);
                string json = Encoding.UTF8.GetString(payload);
                var node = JsonNode.Parse(json);
                if (node?["app"]?.ToString() == "com.tencent.multimsg")
                {
                    var detail = node["meta"]?["detail"];
                    string? resId = detail?["resid"]?.ToString();
                    string? title = detail?["source"]?.ToString();
                    string? summary = detail?["summary"]?.ToString();
                    List<string> preview = [];
                    if (detail?["news"] is JsonArray news)
                    {
                        foreach (var item in news)
                        {
                            if (item?["text"]?.ToString() is { } text) preview.Add(text);
                        }
                    }

                    var entity = new MultiMsgEntity(resId, title, preview, summary)
                    {
                        FileName = ParseExtraFileName(node),
                        Uniseq = detail?["uniseq"]?.ToString()
                    };
                    return entity;
                }
            }
            catch
            {
                return null;
            }
        }

        if (target.RichMsg is { ServiceId: 35 } richMsg && !richMsg.BytesTemplate1.IsEmpty)
        {
            try
            {
                var xmlBytes = ZCompression.ZDecompressPrefixed(richMsg.BytesTemplate1.Span);
                using var xmlReader = XmlReader.Create(new MemoryStream(xmlBytes));
                xmlReader.Read();

                var doc = new XmlDocument();
                doc.Load(xmlReader);
                var msg = doc["msg"];
                var titles = msg?["item"]?.SelectNodes("title");
                string? resId = msg?.Attributes?["m_resid"]?.Value;
                if (string.IsNullOrEmpty(resId) && richMsg.BytesMsgResid is { Length: > 0 })
                {
                    resId = Encoding.UTF8.GetString(richMsg.BytesMsgResid.Span);
                }

                return new MultiMsgEntity(
                    resId ?? string.Empty,
                    titles is { Count: > 0 } ? titles[0]?.InnerText : null,
                    titles is { Count: > 1 }
                        ? Enumerable.Range(1, titles.Count - 1).Select(i => titles[i]?.InnerText ?? string.Empty).ToList()
                        : null,
                    msg?["item"]?["summary"]?.InnerText
                )
                {
                    FileName = msg?.Attributes?["m_fileName"]?.Value
                };
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    internal void ResolveNestedResId(string outerResId, IReadOnlyCollection<string> availableFileNames)
    {
        if (!string.IsNullOrEmpty(ResId)) return;

        foreach (var candidate in new[] { FileName, Uniseq })
        {
            if (string.IsNullOrEmpty(candidate) || !availableFileNames.Contains(candidate)) continue;
            ResId = LongMsgResId.EncodeNested(outerResId, candidate);
            return;
        }
    }

    private static string? ParseExtraFileName(JsonNode? node)
    {
        var extra = node?["extra"];
        if (extra is JsonValue value)
        {
            if (!value.TryGetValue<string>(out var raw) || string.IsNullOrWhiteSpace(raw)) return null;
            try
            {
                extra = JsonNode.Parse(raw);
            }
            catch
            {
                return null;
            }
        }

        return (extra as JsonObject)?["filename"]?.ToString();
    }

    private static byte[] Adler32(ReadOnlySpan<byte> data)
    {
        uint a = 1, b = 0;
        foreach (byte t in data)
        {
            a = (a + t) % 65521;
            b = (b + a) % 65521;
        }
        return BitConverter.GetBytes((a << 16) | b);
    }
}