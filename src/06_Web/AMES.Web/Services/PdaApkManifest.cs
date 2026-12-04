using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using AMES.Contracts.Dto;

namespace AMES.Web.Services;

public static class PdaApkManifest
{
    private const int MaxManifestBytes = 1024 * 1024;
    private const string AndroidNamespace = "http://schemas.android.com/apk/res/android";

    public static PdaBuildVersionDto Read(byte[] apk)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(apk, writable: false), ZipArchiveMode.Read);
            var entry = zip.GetEntry("AndroidManifest.xml");
            if (entry is null || entry.Length is < 8 or > MaxManifestBytes)
                throw InvalidApk();
            var manifest = new byte[(int)entry.Length];
            using var stream = entry.Open();
            stream.ReadExactly(manifest);
            return ReadManifest(manifest);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException or EndOfStreamException or IndexOutOfRangeException)
        {
            throw InvalidApk();
        }
    }

    private static PdaBuildVersionDto ReadManifest(ReadOnlySpan<byte> xml)
    {
        // Android resource XML contains a string pool followed by nodes with typed attributes.
        if (Word(xml) != 0x0003 || Word(xml[2..]) != 8 || Number(xml[4..]) != xml.Length)
            throw InvalidApk();

        ReadOnlySpan<byte> pool = default;
        for (int offset = 8; offset < xml.Length;)
        {
            var remainder = xml[offset..];
            var type = Word(remainder);
            var headerSize = Word(remainder[2..]);
            var size = checked((int)Number(remainder[4..]));
            if (headerSize < 8 || size < headerSize || size > remainder.Length)
                throw InvalidApk();

            var chunk = remainder[..size];
            if (type == 0x0001)
                pool = chunk;
            if (type == 0x0102)
                return ReadRoot(pool, chunk[headerSize..]);

            offset += size;
        }
        throw InvalidApk();
    }

    private static PdaBuildVersionDto ReadRoot(ReadOnlySpan<byte> pool, ReadOnlySpan<byte> element)
    {
        if (StringAt(pool, Number(element[4..])) != "manifest")
            throw InvalidApk();

        int start = Word(element[8..]);
        int size = Word(element[10..]);
        int count = Word(element[12..]);
        if (start < 20 || size < 20 || start + (long)size * count > element.Length)
            throw InvalidApk();

        string? package = null, versionName = null;
        int versionCode = 0;
        for (var i = 0; i < count; i++)
        {
            var attr = element.Slice(start + size * i, size);
            var nsIndex = Number(attr);
            var name = StringAt(pool, Number(attr[4..]));
            var type = attr[15];
            var data = Number(attr[16..]);
            if (nsIndex == uint.MaxValue)
            {
                if (name == "package" && type == 3) package = StringAt(pool, data);
                continue;
            }

            if (StringAt(pool, nsIndex) != AndroidNamespace) continue;
            if (name == "versionName" && type == 3) versionName = StringAt(pool, data).Trim();
            if (name == "versionCode" && type is 0x10 or 0x11) versionCode = checked((int)data);
            if (name == "versionCodeMajor" && data != 0) throw InvalidApk();
        }

        if (package != "com.seyon.ames.pda" || versionCode <= 0 || versionName is not { Length: > 0 and <= 64 })
            throw InvalidApk();
        return new(versionCode, versionName);
    }

    private static string StringAt(ReadOnlySpan<byte> pool, uint index)
    {
        var headerSize = Word(pool[2..]);
        var count = Number(pool[8..]);
        if (headerSize < 28 || index >= count || headerSize + 4L * count > pool.Length)
            throw InvalidApk();

        var flags = Number(pool[16..]);
        var start = Number(pool[20..]);
        var position = checked((int)(start + Number(pool[(headerSize + 4 * (int)index)..])));
        var value = pool[position..];
        if ((flags & 0x100) != 0)
        {
            _ = Utf8Length(ref value);
            int utf8Length = Utf8Length(ref value);
            return Encoding.UTF8.GetString(value[..utf8Length]);
        }

        int length = Word(value);
        value = value[2..];
        if ((length & 0x8000) != 0)
        {
            length = ((length & 0x7fff) << 16) | Word(value);
            value = value[2..];
        }
        return Encoding.Unicode.GetString(value[..checked(length * 2)]);
    }

    private static int Utf8Length(ref ReadOnlySpan<byte> bytes)
    {
        int length = bytes[0];
        bytes = bytes[1..];
        if ((length & 0x80) == 0) return length;
        length = ((length & 0x7f) << 8) | bytes[0];
        bytes = bytes[1..];
        return length;
    }

    private static ushort Word(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint Number(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static InvalidDataException InvalidApk() => new("Invalid EOS PDA Android manifest.");
}
