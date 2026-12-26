using System.Text;
using System.Text.Json.Nodes;
using Lagrange.Core.Internal.Events.Message;
using Lagrange.Core.Internal.Packets.Message;
using Lagrange.Core.Message.Entities;
using Lagrange.Core.Utility.Compression;

namespace Lagrange.Core.Test.Message;

[Parallelizable]
public class MultiMsgForwardTest
{
    private const string OuterResId = "OuterResId==";
    private const string InnerFileName = "InnerFileName";

    [Test]
    public void Decode_PlainResId_TargetsRootItem()
    {
        var (outerResId, fileName) = LongMsgResId.Decode(OuterResId);

        Assert.That(outerResId, Is.EqualTo(OuterResId));
        Assert.That(fileName, Is.EqualTo(LongMsgResId.RootFileName));
    }

    [Test]
    public void Decode_NestedResId_TargetsInnerItem()
    {
        var (outerResId, fileName) = LongMsgResId.Decode(LongMsgResId.EncodeNested(OuterResId, InnerFileName));

        Assert.That(outerResId, Is.EqualTo(OuterResId));
        Assert.That(fileName, Is.EqualTo(InnerFileName));
    }

    [Test]
    public void Parse_NestedCardWithoutResId_ResolvesCompositeResId()
    {
        var json = $$"""
        {
          "app": "com.tencent.multimsg",
          "config": { "autosize": 1, "forward": 1, "round": 1, "type": "normal", "width": 300 },
          "meta": {
            "detail": {
              "news": [],
              "resid": "",
              "source": "聊天记录",
              "summary": "查看2条转发消息",
              "uniseq": "{{InnerFileName}}"
            }
          },
          "desc": "[聊天记录]",
          "extra": "{\"filename\":\"{{InnerFileName}}\",\"tsum\":2}",
          "prompt": "[聊天记录]",
          "ver": "0.0.0.5",
          "view": "contact"
        }
        """;
        var elem = new Elem { LightAppElem = new LightAppElem { BytesData = Compress(json) } };

        var entity = (MultiMsgEntity)((IMessageEntity)new MultiMsgEntity()).Parse([elem], elem)!;
        Assert.That(entity.ResId, Is.Empty);

        entity.ResolveNestedResId(OuterResId, [LongMsgResId.RootFileName, InnerFileName]);

        Assert.That(entity.ResId, Is.EqualTo(LongMsgResId.EncodeNested(OuterResId, InnerFileName)));
    }

    [Test]
    public void Build_NestedCard_SplitsCompositeResId()
    {
        var entity = new MultiMsgEntity(LongMsgResId.EncodeNested(OuterResId, InnerFileName));

        var elems = ((IMessageEntity)entity).Build();
        var payload = ZCompression.ZDecompress(elems[0].LightAppElem!.BytesData.Span[1..], false);
        var node = JsonNode.Parse(Encoding.UTF8.GetString(payload));

        Assert.That(node?["meta"]?["detail"]?["resid"]?.ToString(), Is.EqualTo(OuterResId));
        Assert.That(node?["meta"]?["detail"]?["uniseq"]?.ToString(), Is.EqualTo(InnerFileName));
        Assert.That(node?["extra"]?.ToString(), Does.Contain(InnerFileName));
    }

    [Test]
    public void Build_OutgoingNestedCard_UsesInlineFileName()
    {
        var entity = new MultiMsgEntity("NestedResId==") { OutgoingFileName = InnerFileName };

        var elems = ((IMessageEntity)entity).Build();
        var payload = ZCompression.ZDecompress(elems[0].LightAppElem!.BytesData.Span[1..], false);
        var node = JsonNode.Parse(Encoding.UTF8.GetString(payload));

        Assert.That(node?["meta"]?["detail"]?["resid"]?.ToString(), Is.EqualTo("NestedResId=="));
        Assert.That(node?["meta"]?["detail"]?["uniseq"]?.ToString(), Is.EqualTo(InnerFileName));
        Assert.That(node?["extra"]?.ToString(), Does.Contain(InnerFileName));
    }

    [Test]
    public void Parse_UncompressedLightApp_BuildsForwardCard()
    {
        var json = $$"""
        {
          "app": "com.tencent.multimsg",
          "meta": {
            "detail": {
              "news": [ { "text": "a" } ],
              "resid": "{{OuterResId}}",
              "source": "聊天记录",
              "summary": "查看1条转发消息",
              "uniseq": "{{InnerFileName}}"
            }
          },
          "extra": "{\"filename\":\"{{InnerFileName}}\",\"tsum\":1}"
        }
        """;
        var bytes = Encoding.UTF8.GetBytes(json);
        var data = new byte[bytes.Length + 1];
        bytes.CopyTo(data, 1);
        var elem = new Elem { LightAppElem = new LightAppElem { BytesData = data } };

        var entity = (MultiMsgEntity)((IMessageEntity)new MultiMsgEntity()).Parse([elem], elem)!;

        Assert.That(entity.ResId, Is.EqualTo(OuterResId));
        Assert.That(entity.FileName, Is.EqualTo(InnerFileName));
    }

    private static byte[] Compress(string json)
    {
        var compressed = ZCompression.ZCompress(json);
        var data = new byte[compressed.Length + 1];
        data[0] = 0x01;
        compressed.CopyTo(data, 1);
        return data;
    }
}
