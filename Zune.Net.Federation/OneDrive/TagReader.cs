using System.Buffers.Binary;
using System.Text;

namespace Zune.Net.Federation.OneDrive;

/// <summary>MusicBrainz ids a tagger such as Picard wrote into a song's file.</summary>
public sealed record MusicBrainzTags(Guid? RecordingId, Guid? ReleaseId, Guid? ArtistId)
{
    public bool IsEmpty => RecordingId == null && ReleaseId == null && ArtistId == null;
}

/// <summary>
/// Reads MusicBrainz ids from the start of an MP3 (ID3v2), WMA (ASF header) or M4A (MP4
/// <c>moov</c>) file, so songs tagged with Picard need no MusicBrainz search. Graph's audio
/// facet doesn't carry these tags, so the indexer reads the file's first bytes itself.
/// </summary>
public static class TagReader
{
    /// <summary>The most a tag block is read to: cover art can make it a few megabytes.</summary>
    public const int MaxTagBytes = 4 * 1024 * 1024;

    // ---- What to read ----

    /// <summary>
    /// Where an MP3's or WMA's tags are, given its first bytes: null if <paramref name="head"/>
    /// already holds them (or there are none), else the byte range to read instead.
    /// </summary>
    public static (long Offset, int Length)? NeededRange(string extension, ReadOnlySpan<byte> head)
    {
        long end;
        switch (extension)
        {
            case ".mp3":
                if (head.Length < 10 || !head[..3].SequenceEqual("ID3"u8))
                    return null;
                end = 10 + SyncSafe(head[6..10]);
                return end > head.Length ? (0, (int)Math.Min(end, MaxTagBytes)) : null;
            case ".wma":
                if (head.Length < 30 || !head[..16].SequenceEqual(s_asfHeader))
                    return null;
                end = (long)BinaryPrimitives.ReadUInt64LittleEndian(head[16..24]);
                return end > head.Length ? (0, (int)Math.Min(end, MaxTagBytes)) : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// One step of finding an M4A's <c>moov</c> box (which holds the tags) from the top-level
    /// boxes in <paramref name="buffer"/>, read from <paramref name="bufferOffset"/>: either
    /// where <c>moov</c> starts in the buffer, or the range to read next. Null if there is none.
    /// </summary>
    public static (int? MoovStart, long Offset, int Length)? Mp4Step(ReadOnlySpan<byte> buffer, long bufferOffset, long fileSize)
    {
        int pos = 0;
        while (pos + 8 <= buffer.Length)
        {
            var (size, header, type) = Box(buffer, pos, fileSize - bufferOffset - pos);
            if (size < header)
                return null;
            if (type == "moov")
                return pos + size <= buffer.Length ? (pos, 0, 0) : (null, bufferOffset + pos, (int)Math.Min(size, MaxTagBytes));
            if (pos + size >= buffer.Length)
            {
                // The box runs past what was read (mdat, usually): look at the one after it.
                long next = bufferOffset + pos + size;
                return next + 8 <= fileSize ? (null, next, HeadBytes) : null;
            }
            pos += (int)size;
        }
        return null;
    }

    /// <summary>How much of a file is read first.</summary>
    public const int HeadBytes = 64 * 1024;

    // ---- Reading ----

    /// <summary>The MusicBrainz ids in a file's tags; empty when it has none (or isn't a format read here).</summary>
    public static MusicBrainzTags Read(string extension, ReadOnlySpan<byte> data)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            switch (extension)
            {
                case ".mp3": ReadId3(data, tags); break;
                case ".wma": ReadAsf(data, tags); break;
                case ".m4a": ReadMp4(data, tags); break;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or DecoderFallbackException)
        {
            // A damaged or cut-off tag: keep whatever was read before it.
        }

        return new MusicBrainzTags(
            Id(tags, "recording"),
            Id(tags, "release"),
            Id(tags, "artist"));
    }

    static Guid? Id(Dictionary<string, string> tags, string key)
    {
        if (!tags.TryGetValue(key, out var value))
            return null;
        // Several artists: "id1/id2", "id1; id2" or null-separated. The first is the main one.
        var first = value.Split(['/', ';', '\0', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        return Guid.TryParse(first, out var id) && id != Guid.Empty ? id : null;
    }

    /// <summary>Tag names (lower case) → which id they hold. Picard's names, then other taggers'.</summary>
    static readonly Dictionary<string, string> s_names = new(StringComparer.OrdinalIgnoreCase)
    {
        // ID3 TXXX, MP4 freeform (com.apple.iTunes) and ASF names.
        ["MusicBrainz Track Id"] = "recording",
        ["MusicBrainz Album Id"] = "release",
        ["MusicBrainz Artist Id"] = "artist",
        ["MusicBrainz/Track Id"] = "recording",
        ["MusicBrainz/Album Id"] = "release",
        ["MusicBrainz/Artist Id"] = "artist",
        ["MUSICBRAINZ_TRACKID"] = "recording",
        ["MUSICBRAINZ_ALBUMID"] = "release",
        ["MUSICBRAINZ_ARTISTID"] = "artist",
    };

    static void Add(Dictionary<string, string> tags, string name, string value)
    {
        if (s_names.TryGetValue(name.TrimEnd('\0').Trim(), out var key) && !tags.ContainsKey(key))
            tags[key] = value.Trim().TrimEnd('\0');
    }

    // ---- ID3v2 (MP3) ----

    static void ReadId3(ReadOnlySpan<byte> data, Dictionary<string, string> tags)
    {
        if (data.Length < 10 || !data[..3].SequenceEqual("ID3"u8))
            return;
        int version = data[3];
        byte flags = data[5];
        if (version is < 3 or > 4)
            return; // ID3v2.2 (three-letter frames) predates the MusicBrainz tags.
        int end = (int)Math.Min(10 + SyncSafe(data[6..10]), data.Length);
        int pos = 10;
        if ((flags & 0x40) != 0 && pos + 4 <= end)
            pos += version == 4 ? (int)SyncSafe(data[pos..(pos + 4)]) : 4 + (int)BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
        bool wholeTagUnsynced = (flags & 0x80) != 0 && version == 3;

        while (pos + 10 <= end)
        {
            var id = data.Slice(pos, 4);
            if (id[0] == 0)
                break; // Padding.
            long size = version == 4 ? SyncSafe(data.Slice(pos + 4, 4)) : BinaryPrimitives.ReadUInt32BigEndian(data[(pos + 4)..]);
            byte formatFlags = data[pos + 9];
            int bodyStart = pos + 10;
            if (size < 0 || bodyStart + size > end)
                break;
            var body = data.Slice(bodyStart, (int)size);
            pos = bodyStart + (int)size;

            bool unsynced = wholeTagUnsynced || (version == 4 && (formatFlags & 0x02) != 0);
            if (version == 4 && (formatFlags & 0x01) != 0 && body.Length >= 4)
                body = body[4..]; // Data length indicator.
            if ((version == 4 && (formatFlags & 0x0C) != 0) || (version == 3 && (formatFlags & 0xC0) != 0))
                continue; // Compressed or encrypted.
            byte[]? copy = unsynced ? Unsync(body) : null;
            ReadOnlySpan<byte> frame = copy ?? body;

            if (id.SequenceEqual("UFID"u8))
            {
                // Owner (Latin-1, null-terminated), then the id. Picard puts the recording id here.
                int zero = frame.IndexOf((byte)0);
                if (zero > 0 && Encoding.Latin1.GetString(frame[..zero]) == "http://musicbrainz.org")
                    Add(tags, "MusicBrainz Track Id", Encoding.ASCII.GetString(frame[(zero + 1)..]));
            }
            else if (id.SequenceEqual("TXXX"u8) && frame.Length > 1)
            {
                var (description, value) = SplitText(frame[0], frame[1..]);
                Add(tags, description, value);
            }
        }
    }

    /// <summary>A TXXX body after its encoding byte: description, terminator, value.</summary>
    static (string Description, string Value) SplitText(byte encoding, ReadOnlySpan<byte> text)
    {
        bool wide = encoding is 1 or 2;
        int split = -1;
        if (wide)
        {
            for (int i = 0; i + 1 < text.Length; i += 2)
                if (text[i] == 0 && text[i + 1] == 0) { split = i; break; }
        }
        else
            split = text.IndexOf((byte)0);
        if (split < 0)
            return (Decode(encoding, text), "");
        int skip = wide ? 2 : 1;
        var valueBytes = text[(split + skip)..];
        // UTF-16 with a BOM: the value carries its own BOM.
        return (Decode(encoding, text[..split]), Decode(encoding, valueBytes));
    }

    static string Decode(byte encoding, ReadOnlySpan<byte> bytes) => encoding switch
    {
        0 => Encoding.Latin1.GetString(bytes),
        1 => bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF
            ? Encoding.BigEndianUnicode.GetString(bytes[2..])
            : Encoding.Unicode.GetString(bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE ? bytes[2..] : bytes),
        2 => Encoding.BigEndianUnicode.GetString(bytes),
        _ => Encoding.UTF8.GetString(bytes),
    };

    static byte[] Unsync(ReadOnlySpan<byte> data)
    {
        var result = new List<byte>(data.Length);
        for (int i = 0; i < data.Length; i++)
        {
            result.Add(data[i]);
            if (data[i] == 0xFF && i + 1 < data.Length && data[i + 1] == 0)
                i++;
        }
        return [.. result];
    }

    static long SyncSafe(ReadOnlySpan<byte> b) => (b[0] & 0x7F) << 21 | (b[1] & 0x7F) << 14 | (b[2] & 0x7F) << 7 | (b[3] & 0x7F);

    // ---- ASF (WMA) ----

    static readonly byte[] s_asfHeader = Guid.Parse("75b22630-668e-11cf-a6d9-00aa0062ce6c").ToByteArray();
    static readonly byte[] s_asfExtendedContent = Guid.Parse("d2d0a440-e307-11d2-97f0-00a0c95ea850").ToByteArray();
    static readonly byte[] s_asfHeaderExtension = Guid.Parse("5fbf03b5-a92e-11cf-8ee3-00c00c205365").ToByteArray();
    static readonly byte[] s_asfMetadata = Guid.Parse("c5f8cbea-5baf-4877-8467-aa8c44fa4cca").ToByteArray();
    static readonly byte[] s_asfMetadataLibrary = Guid.Parse("44231c94-9498-49d1-a141-1d134e457054").ToByteArray();

    static void ReadAsf(ReadOnlySpan<byte> data, Dictionary<string, string> tags)
    {
        if (data.Length < 30 || !data[..16].SequenceEqual(s_asfHeader))
            return;
        long headerEnd = Math.Min((long)BinaryPrimitives.ReadUInt64LittleEndian(data[16..24]), data.Length);
        ReadAsfObjects(data[30..(int)headerEnd], tags);
    }

    static void ReadAsfObjects(ReadOnlySpan<byte> objects, Dictionary<string, string> tags)
    {
        int pos = 0;
        while (pos + 24 <= objects.Length)
        {
            var guid = objects.Slice(pos, 16);
            long size = (long)BinaryPrimitives.ReadUInt64LittleEndian(objects[(pos + 16)..]);
            if (size < 24)
                return;
            var body = objects.Slice(pos + 24, (int)Math.Min(size - 24, objects.Length - pos - 24));
            if (guid.SequenceEqual(s_asfExtendedContent))
                ReadAsfExtendedContent(body, tags);
            else if (guid.SequenceEqual(s_asfHeaderExtension) && body.Length >= 22)
                ReadAsfObjects(body[22..], tags); // Reserved GUID, reserved word, data size.
            else if (guid.SequenceEqual(s_asfMetadata) || guid.SequenceEqual(s_asfMetadataLibrary))
                ReadAsfMetadata(body, tags);
            if (size > objects.Length - pos)
                return;
            pos += (int)size;
        }
    }

    static void ReadAsfExtendedContent(ReadOnlySpan<byte> body, Dictionary<string, string> tags)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body);
        int pos = 2;
        for (int i = 0; i < count && pos + 2 <= body.Length; i++)
        {
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(body[pos..]);
            string name = Encoding.Unicode.GetString(body.Slice(pos + 2, nameLength));
            pos += 2 + nameLength;
            int type = BinaryPrimitives.ReadUInt16LittleEndian(body[pos..]);
            int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(body[(pos + 2)..]);
            var value = body.Slice(pos + 4, valueLength);
            pos += 4 + valueLength;
            if (type == 0)
                Add(tags, name, Encoding.Unicode.GetString(value));
        }
    }

    static void ReadAsfMetadata(ReadOnlySpan<byte> body, Dictionary<string, string> tags)
    {
        int count = BinaryPrimitives.ReadUInt16LittleEndian(body);
        int pos = 2;
        for (int i = 0; i < count && pos + 12 <= body.Length; i++)
        {
            // Language index, stream number, name length, data type, data length.
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(body[(pos + 4)..]);
            int type = BinaryPrimitives.ReadUInt16LittleEndian(body[(pos + 6)..]);
            int dataLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[(pos + 8)..]);
            string name = Encoding.Unicode.GetString(body.Slice(pos + 12, nameLength));
            var value = body.Slice(pos + 12 + nameLength, dataLength);
            pos += 12 + nameLength + dataLength;
            if (type == 0)
                Add(tags, name, Encoding.Unicode.GetString(value));
        }
    }

    // ---- MP4 (M4A) ----

    /// <summary>A box at <paramref name="pos"/>: its size (header included), header size and type.</summary>
    static (long Size, int Header, string Type) Box(ReadOnlySpan<byte> data, int pos, long remaining)
    {
        long size = BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
        string type = Encoding.Latin1.GetString(data.Slice(pos + 4, 4));
        int header = 8;
        if (size == 1)
        {
            if (pos + 16 > data.Length)
                return (0, 16, type);
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(data[(pos + 8)..]);
            header = 16;
        }
        else if (size == 0)
            size = remaining; // Runs to the end of the file.
        return (size, header, type);
    }

    /// <summary><paramref name="data"/> holds the <c>moov</c> box among top-level boxes (or starts with it).</summary>
    static void ReadMp4(ReadOnlySpan<byte> data, Dictionary<string, string> tags) =>
        WalkMp4(data, tags, ["moov", "udta", "meta", "ilst"], 0);

    static void WalkMp4(ReadOnlySpan<byte> data, Dictionary<string, string> tags, string[] path, int depth)
    {
        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            var (size, header, type) = Box(data, pos, data.Length - pos);
            if (size < header)
                return;
            int end = (int)Math.Min(pos + size, data.Length);
            var body = data[(pos + header)..end];
            if (depth < path.Length && type == path[depth])
            {
                // "meta" is a full box: version and flags come first.
                WalkMp4(type == "meta" && body.Length >= 4 ? body[4..] : body, tags, path, depth + 1);
            }
            else if (depth == path.Length && type == "----")
                ReadFreeform(body, tags);
            if (pos + size > data.Length)
                return;
            pos += (int)size;
        }
    }

    /// <summary>A "----" item: mean (com.apple.iTunes), name, data.</summary>
    static void ReadFreeform(ReadOnlySpan<byte> item, Dictionary<string, string> tags)
    {
        string? mean = null, name = null, value = null;
        int pos = 0;
        while (pos + 8 <= item.Length)
        {
            var (size, header, type) = Box(item, pos, item.Length - pos);
            if (size < header || pos + size > item.Length)
                return;
            var body = item.Slice(pos + header, (int)size - header);
            switch (type)
            {
                case "mean" when body.Length >= 4: mean = Encoding.UTF8.GetString(body[4..]); break;
                case "name" when body.Length >= 4: name = Encoding.UTF8.GetString(body[4..]); break;
                case "data" when body.Length >= 8: value ??= Encoding.UTF8.GetString(body[8..]); break;
            }
            pos += (int)size;
        }
        if (mean == "com.apple.iTunes" && name != null && value != null)
            Add(tags, name, value);
    }
}
