using System.Text;

namespace PoE2Sidecar.Core.Logs;

/// <summary>
/// Reads new lines appended to Client.txt. The file is opened read-only with full sharing,
/// so the game can keep writing (and even rotate or delete it) while we read.
/// </summary>
public sealed class LogTailer
{
    private readonly List<byte> _partial = new();

    public LogTailer(string path, long startOffset)
    {
        Path = path;
        Offset = startOffset;
    }

    public string Path { get; }

    /// <summary>Byte offset just after the last complete line returned.</summary>
    public long Offset { get; private set; }

    /// <summary>Reads complete lines appended since the last call, each with the byte offset where it starts.</summary>
    public List<(long Offset, string Text)> ReadNewLines(long maxBytes = 256L * 1024 * 1024)
    {
        var result = new List<(long, string)>();
        if (!File.Exists(Path)) return result;

        using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

        if (fs.Length < Offset + _partial.Count)
        {
            // The log was truncated or replaced: start again from the top.
            Offset = 0;
            _partial.Clear();
        }
        if (fs.Length == Offset + _partial.Count) return result;

        fs.Seek(Offset + _partial.Count, SeekOrigin.Begin);
        var buf = new byte[1 << 16];
        long budget = maxBytes;
        int read;
        while (budget > 0 && (read = fs.Read(buf, 0, (int)Math.Min(buf.Length, budget))) > 0)
        {
            budget -= read;
            int segStart = 0;
            for (int i = 0; i < read; i++)
            {
                if (buf[i] != (byte)'\n') continue;
                int segLen = i - segStart;
                long lineBytes = _partial.Count + segLen + 1;
                string text;
                if (_partial.Count > 0)
                {
                    _partial.AddRange(new ArraySegment<byte>(buf, segStart, segLen));
                    var all = _partial.ToArray();
                    text = Decode(all, 0, all.Length);
                    _partial.Clear();
                }
                else
                {
                    text = Decode(buf, segStart, segLen);
                }
                result.Add((Offset, text));
                Offset += lineBytes;
                segStart = i + 1;
            }
            if (segStart < read) _partial.AddRange(new ArraySegment<byte>(buf, segStart, read - segStart));
        }
        return result;
    }

    private static string Decode(byte[] bytes, int index, int count)
    {
        if (count > 0 && bytes[index + count - 1] == (byte)'\r') count--;
        return Encoding.UTF8.GetString(bytes, index, count);
    }
}
