using Lagrange.Core.Events;
using Lagrange.Core.Internal.Packets.Message;

namespace Lagrange.Core.Internal.Events.Message;

internal class LongMsgRecvEventReq(bool isGroup, string resId) : ProtocolEvent
{
    public bool IsGroup { get; } = isGroup;

    public string ResId { get; } = resId;
}

internal class LongMsgRecvEventResp(Dictionary<string, List<CommonMessage>> items) : ProtocolEvent
{
    public IReadOnlyDictionary<string, List<CommonMessage>> Items { get; } = items;
}

internal static class LongMsgResId
{
    public const string RootFileName = "MultiMsg";

    private const char NestedSeparator = ':';

    public static string EncodeNested(string outerResId, string fileName) =>
        $"{outerResId}{NestedSeparator}{fileName}";

    public static (string OuterResId, string FileName) Decode(string resId)
    {
        var index = resId.IndexOf(NestedSeparator);
        return index > 0 && index < resId.Length - 1
            ? (resId[..index], resId[(index + 1)..])
            : (resId, RootFileName);
    }
}
