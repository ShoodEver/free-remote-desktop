using System.Security.Cryptography;
using System.Text.Json;

namespace AvantRD.Agent.Core;

// Clipboard content: "text" (UTF-8 bytes) or "image" (PNG bytes).
public sealed record ClipboardItem(string Kind, byte[] Data)
{
    public const string Text = "text";
    public const string Image = "image";

    // Same content = same hash (used to avoid sending a copy back to where it came from).
    public string Hash
    {
        get
        {
            var prefix = System.Text.Encoding.UTF8.GetBytes(Kind + ":");
            var all = new byte[prefix.Length + Data.Length];
            prefix.CopyTo(all, 0);
            Data.CopyTo(all, prefix.Length);
            return Convert.ToHexString(SHA256.HashData(all));
        }
    }
}

// Clipboard over the "clipboard" data channel, both ways. The content is base64 in chunks:
//   { t:'clip', id, k:'text'|'image', i: chunk index, n: chunk count, d: base64 piece }
// Goes only between the two PCs (or through TURN) - never stored on the server.
public static class ClipboardMessages
{
    public const int MaxBytes = 16 * 1024 * 1024; // larger content is not sent
    private const int ChunkChars = 16_000;

    public static List<string> Split(ClipboardItem item, int id)
    {
        var base64 = Convert.ToBase64String(item.Data);
        var count = Math.Max(1, (base64.Length + ChunkChars - 1) / ChunkChars);
        var chunks = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var start = i * ChunkChars;
            var piece = base64.Substring(start, Math.Min(ChunkChars, base64.Length - start));
            chunks.Add(JsonSerializer.Serialize(new { t = "clip", id, k = item.Kind, i, n = count, d = piece }));
        }
        return chunks;
    }

    // Collects the chunks of one item (they arrive in order on an ordered channel).
    public sealed class Assembler
    {
        private int _id = -1;
        private string _kind = "";
        private int _count;
        private int _next;
        private System.Text.StringBuilder _base64 = new();

        // Returns the item when its last chunk arrives, otherwise null. Bad data is ignored.
        public ClipboardItem? Add(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var m = doc.RootElement;
                if (m.GetProperty("t").GetString() != "clip")
                    return null;

                var id = m.GetProperty("id").GetInt32();
                var index = m.GetProperty("i").GetInt32();
                var count = m.GetProperty("n").GetInt32();
                var kind = m.GetProperty("k").GetString() ?? "";

                if (index == 0)
                {
                    _id = id;
                    _kind = kind;
                    _count = count;
                    _next = 0;
                    _base64 = new();
                }

                if (id != _id || index != _next || count != _count)
                    return null; // out of order / mixed - wait for a new item

                _base64.Append(m.GetProperty("d").GetString());
                _next++;
                if ((long)_base64.Length * 3 / 4 > MaxBytes)
                {
                    _id = -1;
                    return null;
                }

                if (_next < _count)
                    return null;

                _id = -1;
                if (_kind is not (ClipboardItem.Text or ClipboardItem.Image))
                    return null;
                return new ClipboardItem(_kind, Convert.FromBase64String(_base64.ToString()));
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                _id = -1;
                return null;
            }
        }
    }
}
