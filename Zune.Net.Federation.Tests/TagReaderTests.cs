using System.Buffers.Binary;
using System.Text;
using Zune.Net.Federation.OneDrive;
using Xunit;

namespace Zune.Net.Federation.Tests;

/// <summary>Builds the tag blocks Picard writes, for the tests.</summary>
public static class TagBytes
{
    public static readonly Guid Recording = Guid.Parse("0383dadf-2a4e-4d10-a46a-e9e041da8eb3");
    public static readonly Guid Release = Guid.Parse("b1f8a5c9-1e1e-4a3b-9f0a-2d3c4b5a6f70");
    public static readonly Guid Artist = Guid.Parse("614e3804-7d34-41ba-857f-811bad7c2b7a");
    public static readonly Guid Artist2 = Guid.Parse("9c9f1380-2516-4fc9-a3e6-f9f61941d090");

    // ---- ID3v2 ----

    public static byte[] Id3(int version, params byte[][] frames)
    {
        var body = frames.SelectMany(f => f).Concat(new byte[256]).ToArray(); // Padding.
        return [.. "ID3"u8, (byte)version, 0, 0, .. SyncSafe(body.Length), .. body];
    }

    public static byte[] Frame(int version, string id, byte[] body) =>
        [.. Encoding.ASCII.GetBytes(id), .. version == 4 ? SyncSafe(body.Length) : BigEndian(body.Length), 0, 0, .. body];

    public static byte[] Ufid(int version, Guid recording) =>
        Frame(version, "UFID", [.. "http://musicbrainz.org"u8, 0, .. Encoding.ASCII.GetBytes(recording.ToString())]);

    public static byte[] TxxxUtf8(string description, string value) =>
        Frame(4, "TXXX", [3, .. Encoding.UTF8.GetBytes(description), 0, .. Encoding.UTF8.GetBytes(value)]);

    public static byte[] TxxxUtf16(string description, string value) =>
        Frame(3, "TXXX", [1, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes(description), 0, 0, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes(value)]);

    public static byte[] Apic(int version, int size) => Frame(version, "APIC", new byte[size]);

    static byte[] SyncSafe(int n) => [(byte)(n >> 21 & 0x7F), (byte)(n >> 14 & 0x7F), (byte)(n >> 7 & 0x7F), (byte)(n & 0x7F)];
    static byte[] BigEndian(int n) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, n); return b; }

    // ---- ASF ----

    /// <summary>An ASF header with an Extended Content Description of string attributes, then some audio.</summary>
    public static byte[] Asf(params (string Name, string Value)[] attributes)
    {
        var records = new List<byte>();
        records.AddRange(LittleEndian16(attributes.Length));
        foreach (var (name, value) in attributes)
        {
            byte[] n = Encoding.Unicode.GetBytes(name + "\0"), v = Encoding.Unicode.GetBytes(value + "\0");
            records.AddRange([.. LittleEndian16(n.Length), .. n, 0, 0, .. LittleEndian16(v.Length), .. v]);
        }
        byte[] ecdo = AsfObject("d2d0a440-e307-11d2-97f0-00a0c95ea850", [.. records]);
        byte[] header = [.. Guid.Parse("75b22630-668e-11cf-a6d9-00aa0062ce6c").ToByteArray(),
            .. LittleEndian64(30 + ecdo.Length), 1, 0, 0, 0, 1, 2, .. ecdo];
        return [.. header, .. new byte[1000]];
    }

    static byte[] AsfObject(string guid, byte[] body) => [.. Guid.Parse(guid).ToByteArray(), .. LittleEndian64(24 + body.Length), .. body];
    static byte[] LittleEndian16(int n) => [(byte)n, (byte)(n >> 8)];
    static byte[] LittleEndian64(long n) { var b = new byte[8]; BinaryPrimitives.WriteInt64LittleEndian(b, n); return b; }

    // ---- MP4 ----

    public static byte[] Box(string type, params byte[][] children)
    {
        var body = children.SelectMany(c => c).ToArray();
        return [.. BigEndian(8 + body.Length), .. Encoding.ASCII.GetBytes(type), .. body];
    }

    public static byte[] Freeform(string name, string value) => Box("----",
        Box("mean", [0, 0, 0, 0, .. "com.apple.iTunes"u8]),
        Box("name", [0, 0, 0, 0, .. Encoding.UTF8.GetBytes(name)]),
        Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. Encoding.UTF8.GetBytes(value)]));

    public static byte[] Moov(params byte[][] items) =>
        Box("moov", Box("mvhd", new byte[100]), Box("udta", Box("meta", [0, 0, 0, 0], Box("hdlr", new byte[25]), Box("ilst", items))));
}

public class TagReaderTests
{
    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Picard_mp3_tags_are_read(int version)
    {
        byte[] file = TagBytes.Id3(version,
            TagBytes.Frame(version, "TIT2", [3, .. "Money for Nothing"u8]),
            TagBytes.Ufid(version, TagBytes.Recording),
            version == 4
                ? TagBytes.TxxxUtf8("MusicBrainz Album Id", TagBytes.Release.ToString())
                : TagBytes.TxxxUtf16("MusicBrainz Album Id", TagBytes.Release.ToString()),
            version == 4
                ? TagBytes.TxxxUtf8("MusicBrainz Artist Id", $"{TagBytes.Artist}\0{TagBytes.Artist2}")
                : TagBytes.TxxxUtf16("MusicBrainz Artist Id", $"{TagBytes.Artist}/{TagBytes.Artist2}"));

        Assert.Null(TagReader.NeededRange(".mp3", file));
        Assert.Equal(new MusicBrainzTags(TagBytes.Recording, TagBytes.Release, TagBytes.Artist), TagReader.Read(".mp3", file));
    }

    [Fact]
    public void Mp3_tags_past_the_first_bytes_are_read_whole()
    {
        // Cover art first: the ids come after the first 64 KB.
        byte[] file = TagBytes.Id3(4, TagBytes.Apic(4, 100_000), TagBytes.Ufid(4, TagBytes.Recording));
        var head = file[..TagReader.HeadBytes];
        Assert.Null(TagReader.Read(".mp3", head).RecordingId);
        Assert.Equal((0L, file.Length), TagReader.NeededRange(".mp3", head)!.Value);
        Assert.Equal(TagBytes.Recording, TagReader.Read(".mp3", file).RecordingId);
    }

    [Fact]
    public void Untagged_and_foreign_files_have_no_ids()
    {
        Assert.True(TagReader.Read(".mp3", TagBytes.Id3(4, TagBytes.Frame(4, "TIT2", [3, .. "x"u8]))).IsEmpty);
        Assert.True(TagReader.Read(".mp3", new byte[64]).IsEmpty);
        Assert.True(TagReader.Read(".wma", new byte[64]).IsEmpty);
        Assert.True(TagReader.Read(".m4a", new byte[64]).IsEmpty);
        // Another tagger's UFID isn't MusicBrainz's.
        byte[] other = TagBytes.Id3(4, TagBytes.Frame(4, "UFID", [.. "http://www.cddb.com/id3/taginfo1.html"u8, 0, .. "123"u8]));
        Assert.True(TagReader.Read(".mp3", other).IsEmpty);
        // A cut-off tag doesn't throw.
        byte[] file = TagBytes.Id3(4, TagBytes.Ufid(4, TagBytes.Recording));
        Assert.True(TagReader.Read(".mp3", file[..20]).IsEmpty);
    }

    [Fact]
    public void Picard_wma_tags_are_read()
    {
        byte[] file = TagBytes.Asf(("WM/AlbumTitle", "Brothers in Arms"), ("MusicBrainz/Track Id", TagBytes.Recording.ToString()),
            ("MusicBrainz/Album Id", TagBytes.Release.ToString()), ("MusicBrainz/Artist Id", TagBytes.Artist.ToString()));
        Assert.Null(TagReader.NeededRange(".wma", file));
        Assert.Equal(new MusicBrainzTags(TagBytes.Recording, TagBytes.Release, TagBytes.Artist), TagReader.Read(".wma", file));
    }

    [Fact]
    public void Picard_m4a_tags_are_found_after_the_audio()
    {
        byte[] ftyp = TagBytes.Box("ftyp", [.. "M4A "u8, 0, 0, 0, 0]);
        byte[] mdat = TagBytes.Box("mdat", new byte[200_000]);
        byte[] moov = TagBytes.Moov(
            TagBytes.Box("\u00a9nam", TagBytes.Box("data", [0, 0, 0, 1, 0, 0, 0, 0, .. "Money for Nothing"u8])),
            TagBytes.Freeform("MusicBrainz Track Id", TagBytes.Recording.ToString()),
            TagBytes.Freeform("MusicBrainz Album Id", TagBytes.Release.ToString()));
        byte[] file = [.. ftyp, .. mdat, .. moov];

        // As the indexer reads it: the first bytes, then the box after mdat, which is moov.
        var step = TagReader.Mp4Step(file.AsSpan(0, TagReader.HeadBytes), 0, file.Length)!.Value;
        Assert.Null(step.MoovStart);
        Assert.Equal(ftyp.Length + mdat.Length, step.Offset);
        var next = file.AsSpan((int)step.Offset).ToArray();
        Assert.Equal(0, TagReader.Mp4Step(next, step.Offset, file.Length)!.Value.MoovStart);
        Assert.Equal(new MusicBrainzTags(TagBytes.Recording, TagBytes.Release, null), TagReader.Read(".m4a", next));

        // moov first (fast start): found in the first read.
        byte[] fastStart = [.. ftyp, .. moov, .. mdat];
        Assert.Equal(ftyp.Length, TagReader.Mp4Step(fastStart.AsSpan(0, TagReader.HeadBytes), 0, fastStart.Length)!.Value.MoovStart);
        Assert.Equal(TagBytes.Recording, TagReader.Read(".m4a", fastStart.AsSpan(ftyp.Length)).RecordingId);
    }
}
