using System.Text;
using CouchCoop.Mod.Protocol;
using CouchCoop.MirrorProtocol.Envelopes;

internal static class BrowserJsonUtf8Tests
{
    internal static void Run()
    {
        object[] values =
        [
            new BrowserPongEnvelope("pong", 1234.5, true, null),
            new BrowserActionResultEnvelope("action-result", "req-中文-🎯", null, "提示🙂", null, Success: true),
            new { note = "中文 🎯 \"quotes\" <tag> & 'single'", list = new[] { 1, 2, 3 } },
        ];
        foreach (var value in values)
        {
            byte[] direct = BrowserJson.SerializeToUtf8Bytes(value);
            byte[] viaString = Encoding.UTF8.GetBytes(BrowserJson.Serialize(value));
            if (!direct.SequenceEqual(viaString))
                throw new Exception("BrowserJson.SerializeToUtf8Bytes must be byte-identical to UTF-8 of Serialize");
        }
    }
}
