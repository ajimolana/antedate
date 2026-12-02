using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Antedate")]
[assembly: System.Reflection.AssemblyProduct("Antedate")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

static class Zone
{
    // "+08:00", "+0800" or "Z" -> offset from UTC.
    public static bool TryParseOffset(string text, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        if (string.IsNullOrEmpty(text)) return false;
        text = text.Trim();
        if (text == "Z") return true;
        var m = Regex.Match(text, @"^([+-])(\d\d):?(\d\d)$");
        if (!m.Success) return false;
        offset = new TimeSpan(int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 0);
        if (m.Groups[1].Value == "-") offset = -offset;
        return offset.TotalHours >= -14 && offset.TotalHours <= 14;
    }

    // Names the time zone a photo was taken in, or null when it's the same as this PC's at that moment.
    public static string Describe(DateTimeOffset moment)
    {
        if (moment.Offset == TimeZoneInfo.Local.GetUtcOffset(moment)) return null;
        switch ((int)moment.Offset.TotalMinutes)
        {
            case 7 * 60: return "WIB";
            case 8 * 60: return "WITA";
            case 9 * 60: return "WIT";
        }
        return "UTC" + (moment.Offset < TimeSpan.Zero ? "-" : "+") + moment.Offset.ToString(@"hh\:mm");
    }
}

// Reads the recording date of MP4 / MOV / 3GP videos (QuickTime / ISO base media format).
static class Video
{
    public static readonly string[] Exts = { ".mp4", ".mov", ".m4v", ".3gp" };
    public static bool Is(string path) { return Exts.Contains(Path.GetExtension(path).ToLowerInvariant()); }

    static readonly Encoding Latin1 = Encoding.GetEncoding(28591);   // atom types are 4 raw bytes

    internal static ulong BE(BinaryReader br, int n)
    {
        ulong v = 0;
        foreach (var b in br.ReadBytes(n)) v = (v << 8) | b;
        return v;
    }

    // Finds a child atom of the given type between start and end. Skips over large atoms (like the video data) without reading them.
    internal static bool FindAtom(BinaryReader br, long start, long end, string type, out long dataStart, out long dataEnd)
    {
        dataStart = dataEnd = 0;
        long pos = start;
        while (pos + 8 <= end)
        {
            br.BaseStream.Position = pos;
            ulong size = BE(br, 4);
            string t = Latin1.GetString(br.ReadBytes(4));
            long header = 8;
            if (size == 1) { size = BE(br, 8); header = 16; }
            else if (size == 0) size = (ulong)(end - pos);
            if (size < (ulong)header || pos + (long)size > end) return false;
            if (t == type) { dataStart = pos + header; dataEnd = pos + (long)size; return true; }
            pos += (long)size;
        }
        return false;
    }

    // iPhones store the local recording time with its time zone in "com.apple.quicktime.creationdate".
    static DateTimeOffset? AppleCreationDate(BinaryReader br, long moovStart, long moovEnd)
    {
        long ms, me;
        if (!FindAtom(br, moovStart, moovEnd, "meta", out ms, out me)) return null;
        br.BaseStream.Position = ms;
        if (BE(br, 4) == 0) ms += 4;   // MP4-style meta has 4 bytes of version/flags first; QuickTime-style doesn't
        long ks, ke, ls, le;
        if (!FindAtom(br, ms, me, "keys", out ks, out ke) || !FindAtom(br, ms, me, "ilst", out ls, out le)) return null;

        br.BaseStream.Position = ks + 4;
        uint count = (uint)BE(br, 4);
        uint index = 0;
        for (uint i = 1; i <= count && br.BaseStream.Position + 8 <= ke; i++)
        {
            long entry = br.BaseStream.Position;
            uint size = (uint)BE(br, 4);
            if (size < 8) return null;
            br.ReadBytes(4);   // namespace, "mdta"
            string name = Encoding.UTF8.GetString(br.ReadBytes((int)size - 8));
            if (name == "com.apple.quicktime.creationdate") { index = i; break; }
            br.BaseStream.Position = entry + size;
        }
        if (index == 0) return null;

        // In "ilst", each item's atom type is the key's 1-based index.
        string itemType = Latin1.GetString(new[] { (byte)(index >> 24), (byte)(index >> 16), (byte)(index >> 8), (byte)index });
        long its, ite, ds, de;
        if (!FindAtom(br, ls, le, itemType, out its, out ite) || !FindAtom(br, its, ite, "data", out ds, out de) || de - ds <= 8) return null;
        br.BaseStream.Position = ds + 8;   // skip data type and locale
        string text = Encoding.UTF8.GetString(br.ReadBytes((int)Math.Min(de - ds - 8, 64))).Trim('\0', ' ');
        text = Regex.Replace(text, @"([+-]\d\d)(\d\d)$", "$1:$2");   // "+0700" -> "+07:00"
        DateTimeOffset d;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
        return null;
    }

    // Returns when recording started, in this PC's local time, and how long the video is.
    public static DateTime? Taken(string file, out TimeSpan duration, out DateTimeOffset? there)
    {
        duration = TimeSpan.Zero; there = null;
        try
        {
            using (var fs = File.OpenRead(file))
            using (var br = new BinaryReader(fs))
            {
                long ms, me;
                if (!FindAtom(br, 0, fs.Length, "moov", out ms, out me)) return null;

                DateTime? fromHeader = null;
                long hs, he;
                if (FindAtom(br, ms, me, "mvhd", out hs, out he))
                {
                    br.BaseStream.Position = hs;
                    int version = br.ReadByte(); br.ReadBytes(3);
                    ulong created = BE(br, version == 1 ? 8 : 4);
                    BE(br, version == 1 ? 8 : 4);   // modification time
                    ulong scale = BE(br, 4);
                    ulong length = BE(br, version == 1 ? 8 : 4);
                    if (scale > 0) duration = TimeSpan.FromSeconds((double)length / scale);
                    // Seconds since 1904-01-01 in UTC.
                    if (created > 0)
                    {
                        var utc = new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(created);
                        if (utc.Year > 1970 && utc < DateTime.UtcNow.AddDays(2)) fromHeader = utc.ToLocalTime();
                    }
                }
                var apple = AppleCreationDate(br, ms, me);
                if (apple.HasValue) { if (Zone.Describe(apple.Value) != null) there = apple; return apple.Value.LocalDateTime; }
                return fromHeader;
            }
        }
        catch { return null; }
    }
}

static class Exif
{
    public const string SaveDate = "Save date";
    static readonly string[] Exts = { ".jpg", ".jpeg", ".heic", ".heif", ".png", ".dng", ".tif", ".tiff", ".cr2", ".nef", ".arw", ".orf", ".rw2", ".pef", ".srw" };
    public static bool IsPhoto(string path) { return Exts.Contains(Path.GetExtension(path).ToLowerInvariant()) || Video.Is(path); }
    public static string Filter
    {
        get
        {
            return "Photos and videos|" + string.Join(";", Exts.Concat(Video.Exts).Select(e => "*" + e))
                 + "|Photos|" + string.Join(";", Exts.Select(e => "*" + e))
                 + "|Videos|" + string.Join(";", Video.Exts.Select(e => "*" + e)) + "|All files|*.*";
        }
    }

    class Tag { public int Type; public uint Count; public uint Value; public long ValPos; }

    static ushort U16(BinaryReader br, bool le) { var b = br.ReadBytes(2); if (!le) Array.Reverse(b); return BitConverter.ToUInt16(b, 0); }
    static uint U32(BinaryReader br, bool le) { var b = br.ReadBytes(4); if (!le) Array.Reverse(b); return BitConverter.ToUInt32(b, 0); }

    static Dictionary<int, Tag> ReadIfd(BinaryReader br, long baseOff, long off, bool le)
    {
        var tags = new Dictionary<int, Tag>();
        br.BaseStream.Position = baseOff + off;
        int n = U16(br, le);
        if (n > 1000) return tags;
        for (int i = 0; i < n; i++)
        {
            int tag = U16(br, le); int type = U16(br, le); uint count = U32(br, le);
            long pos = br.BaseStream.Position; uint val = U32(br, le);
            tags[tag] = new Tag { Type = type, Count = count, Value = val, ValPos = pos };
        }
        return tags;
    }

    static string Ascii(BinaryReader br, long baseOff, Dictionary<int, Tag> tags, int id)
    {
        Tag t;
        if (tags == null || !tags.TryGetValue(id, out t) || t.Type != 2) return null;
        br.BaseStream.Position = t.Count <= 4 ? t.ValPos : baseOff + t.Value;
        return Encoding.ASCII.GetString(br.ReadBytes((int)Math.Min(t.Count, 64))).Trim('\0', ' ');
    }

    // Returns the date text and, when the camera stored it, the matching time zone offset (e.g. "+08:00").
    // "saved" is true when the only date is DateTime: when the file was last saved, which for an edited photo
    // is the time of the edit rather than when it was taken.
    static string TiffDate(BinaryReader br, long baseOff, out string offset, out bool saved)
    {
        offset = null; saved = false;
        br.BaseStream.Position = baseOff;
        string order = Encoding.ASCII.GetString(br.ReadBytes(2));
        bool le;
        if (order == "II") le = true; else if (order == "MM") le = false; else return null;
        U16(br, le);
        var ifd0 = ReadIfd(br, baseOff, U32(br, le), le);
        Dictionary<int, Tag> ex = ifd0.ContainsKey(0x8769) ? ReadIfd(br, baseOff, ifd0[0x8769].Value, le) : null;
        // Each date tag has its own offset tag: DateTimeOriginal -> OffsetTimeOriginal, and so on.
        foreach (var pair in new[] { new[] { 0x9003, 0x9011 }, new[] { 0x9004, 0x9012 } })
        {
            string d = Ascii(br, baseOff, ex, pair[0]);
            if (d != null) { offset = Ascii(br, baseOff, ex, pair[1]); return d; }
        }
        string dt = Ascii(br, baseOff, ifd0, 0x0132);
        if (dt != null) { offset = Ascii(br, baseOff, ex, 0x9010); saved = true; }
        return dt;
    }

    // XMP (text metadata, used in PNG files): returns the date as "yyyy:MM:dd HH:mm:ss" like EXIF, plus its offset.
    // CreateDate / DateCreated / DateTimeOriginal mean when it was taken; ModifyDate is only when it was saved.
    static string XmpDate(string xml, out string offset, out bool saved)
    {
        offset = null; saved = false;
        foreach (var names in new[] { "exif:DateTimeOriginal|photoshop:DateCreated|xmp:CreateDate", "xmp:ModifyDate" })
        {
            var m = Regex.Match(xml, @"(?:" + names + @")\s*(?:=\s*""|>)\s*(\d{4})-(\d\d)-(\d\d)T(\d\d):(\d\d)(?::(\d\d))?(?:\.\d+)?(Z|[+-]\d\d:?\d\d)?");
            if (!m.Success) continue;
            saved = names == "xmp:ModifyDate";
            offset = m.Groups[7].Success ? m.Groups[7].Value : null;
            return m.Groups[1].Value + ":" + m.Groups[2].Value + ":" + m.Groups[3].Value + " " + m.Groups[4].Value + ":" + m.Groups[5].Value + ":"
                 + (m.Groups[6].Success ? m.Groups[6].Value : "00");
        }
        return null;
    }

    // PNG: EXIF is in an "eXIf" chunk, XMP in an "iTXt" chunk named "XML:com.adobe.xmp".
    static string PngDate(BinaryReader br, out string offset, out bool saved)
    {
        offset = null; saved = false;
        string exifDate = null, exifOffset = null, xmpDate = null, xmpOffset = null;
        bool exifSaved = false, xmpSaved = false;
        var fs = br.BaseStream;
        long pos = 8;
        while (pos + 12 <= fs.Length)
        {
            fs.Position = pos;
            long len = (long)Video.BE(br, 4);
            string type = Encoding.ASCII.GetString(br.ReadBytes(4));
            long data = pos + 8;
            if (type == "IDAT" || type == "IEND") { if (type == "IEND") break; }
            else if (type == "eXIf" && exifDate == null)
            {
                exifDate = TiffDate(br, data, out exifOffset, out exifSaved);
            }
            else if (type == "iTXt" && xmpDate == null && len < 4 * 1024 * 1024)
            {
                var body = br.ReadBytes((int)len);
                int k = Array.IndexOf(body, (byte)0);
                if (k > 0 && Encoding.ASCII.GetString(body, 0, k) == "XML:com.adobe.xmp" && k + 3 < body.Length)
                {
                    bool compressed = body[k + 1] == 1;
                    int p = k + 3;
                    p = Array.IndexOf(body, (byte)0, p) + 1;   // language tag
                    p = Array.IndexOf(body, (byte)0, p) + 1;   // translated keyword
                    if (p > 0 && p <= body.Length)
                    {
                        string xml;
                        if (!compressed) xml = Encoding.UTF8.GetString(body, p, body.Length - p);
                        else
                            using (var z = new System.IO.Compression.DeflateStream(new MemoryStream(body, p + 2, body.Length - p - 2), System.IO.Compression.CompressionMode.Decompress))
                            using (var r = new StreamReader(z, Encoding.UTF8)) xml = r.ReadToEnd();
                        xmpDate = XmpDate(xml, out xmpOffset, out xmpSaved);
                    }
                }
            }
            pos = data + len + 4;   // data + CRC
        }
        // Prefer a real "taken" date from either place over a "last saved" one.
        if (exifDate != null && !exifSaved) { offset = exifOffset; return exifDate; }
        if (xmpDate != null && !xmpSaved) { offset = xmpOffset; return xmpDate; }
        if (exifDate != null) { offset = exifOffset; saved = true; return exifDate; }
        if (xmpDate != null) { offset = xmpOffset; saved = true; return xmpDate; }
        return null;
    }

    static ulong Num(BinaryReader br, int bytes) { return bytes == 0 ? 0 : Video.BE(br, bytes); }

    // HEIC/HEIF (iPhone photos): the EXIF block is an item named "Exif" inside the "meta" box.
    // "iinf" says which item ID it has, and "iloc" says where its bytes are in the file.
    // Returns the file position of the TIFF header inside it, or -1.
    static long HeifExifStart(BinaryReader br)
    {
        long len = br.BaseStream.Length, ms, me;
        if (!Video.FindAtom(br, 0, len, "meta", out ms, out me)) return -1;
        ms += 4;   // version and flags

        // iinf: find the item ID of type "Exif".
        long s, e;
        if (!Video.FindAtom(br, ms, me, "iinf", out s, out e)) return -1;
        br.BaseStream.Position = s;
        int ver = br.ReadByte(); br.ReadBytes(3);
        long pos = s + 4 + (ver == 0 ? 2 : 4);
        uint exifId = 0;
        while (exifId == 0 && pos + 8 <= e)
        {
            br.BaseStream.Position = pos;
            long size = (long)Video.BE(br, 4);
            string type = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (size < 8) return -1;
            if (type == "infe")
            {
                int iv = br.ReadByte(); br.ReadBytes(3);
                if (iv >= 2)
                {
                    uint id = (uint)Video.BE(br, iv == 2 ? 2 : 4);
                    br.ReadBytes(2);   // protection index
                    if (Encoding.ASCII.GetString(br.ReadBytes(4)) == "Exif") exifId = id;
                }
            }
            pos += size;
        }
        if (exifId == 0) return -1;

        // iloc: find where that item's bytes are.
        if (!Video.FindAtom(br, ms, me, "iloc", out s, out e)) return -1;
        br.BaseStream.Position = s;
        ver = br.ReadByte(); br.ReadBytes(3);
        int b1 = br.ReadByte(), b2 = br.ReadByte();
        int offSize = b1 >> 4, lenSize = b1 & 15, baseSize = b2 >> 4, idxSize = ver >= 1 ? b2 & 15 : 0;
        uint count = (uint)Video.BE(br, ver < 2 ? 2 : 4);
        for (uint i = 0; i < count && br.BaseStream.Position < e; i++)
        {
            uint id = (uint)Video.BE(br, ver < 2 ? 2 : 4);
            int method = ver >= 1 ? (int)(Video.BE(br, 2) & 15) : 0;
            br.ReadBytes(2);   // data reference index
            long baseOff = (long)Num(br, baseSize);
            int extents = (int)Video.BE(br, 2);
            long first = -1;
            for (int x = 0; x < extents; x++)
            {
                Num(br, idxSize);
                long off = (long)Num(br, offSize);
                Num(br, lenSize);
                if (x == 0) first = baseOff + off;
            }
            if (id != exifId) continue;
            if (first < 0) return -1;
            if (method == 1)
            {
                // Stored inside the "idat" box instead of at a file offset.
                long ds, de;
                if (!Video.FindAtom(br, ms, me, "idat", out ds, out de)) return -1;
                first += ds;
            }
            else if (method != 0) return -1;
            // The item starts with a 4-byte offset to the TIFF header (which usually follows "Exif\0\0").
            br.BaseStream.Position = first;
            long tiff = first + 4 + (long)Video.BE(br, 4);
            return tiff < len ? tiff : -1;
        }
        return -1;
    }

    static string ExifString(string file, out string offset, out bool saved)
    {
        offset = null; saved = false;
        try
        {
            using (var fs = File.OpenRead(file))
            using (var br = new BinaryReader(fs))
            {
                var head = br.ReadBytes(4);
                if (head.Length < 4) return null;
                if (head[0] == 0x89 && head[1] == 'P' && head[2] == 'N' && head[3] == 'G')
                    return PngDate(br, out offset, out saved);
                if (head[0] == 0xFF && head[1] == 0xD8)
                {
                    fs.Position = 2;
                    while (fs.Position < fs.Length - 4)
                    {
                        if (br.ReadByte() != 0xFF) return null;
                        int marker = br.ReadByte();
                        if (marker == 0xDA || marker == 0xD9) return null;
                        int len = U16(br, false);
                        long start = fs.Position;
                        if (marker == 0xE1 && Encoding.ASCII.GetString(br.ReadBytes(6)).StartsWith("Exif"))
                            return TiffDate(br, start + 6, out offset, out saved);
                        fs.Position = start + len - 2;
                    }
                    return null;
                }
                fs.Position = 4;
                if (Encoding.ASCII.GetString(br.ReadBytes(4)) == "ftyp")
                {
                    long tiff = HeifExifStart(br);
                    return tiff < 0 ? null : TiffDate(br, tiff, out offset, out saved);
                }
                return TiffDate(br, 0, out offset, out saved);
            }
        }
        catch { return null; }
    }

    // Returns the date taken in this PC's time zone. "there" is the same moment in the time zone it was taken in,
    // but only when that differs from this PC's (e.g. "WITA" for a photo taken in Bali, viewed on a PC set to WIB).
    public static DateTime? Taken(string file, out string source, out TimeSpan duration, out DateTimeOffset? there)
    {
        source = ""; there = null;
        duration = TimeSpan.Zero;
        DateTime d;
        if (Video.Is(file))
        {
            var v = Video.Taken(file, out duration, out there);
            if (v.HasValue) { source = "Video info"; return v; }
        }
        string offsetText = null;
        bool saved = false;
        string s = Video.Is(file) ? null : ExifString(file, out offsetText, out saved);
        if (s != null && s.Length >= 19 && DateTime.TryParseExact(s.Substring(0, 19), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out d))
        {
            // "Save date": the file only says when it was last saved, not when it was taken.
            source = saved ? SaveDate : "Photo info";
            // The EXIF date is the camera's clock time. With its time zone known, convert it to the same moment on this PC.
            TimeSpan offset;
            if (Zone.TryParseOffset(offsetText, out offset))
            {
                var moment = new DateTimeOffset(d, offset);
                if (Zone.Describe(moment) != null) there = moment;
                return moment.LocalDateTime;
            }
            return d;
        }
        var m = Regex.Match(Path.GetFileName(file), @"((?:19|20)\d\d)[-_.]?(\d\d)[-_.]?(\d\d)[ _\-T]?(\d\d)[-_.:]?(\d\d)[-_.:]?(\d\d)");
        if (m.Success)
        {
            try
            {
                d = new DateTime(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value),
                                 int.Parse(m.Groups[4].Value), int.Parse(m.Groups[5].Value), int.Parse(m.Groups[6].Value));
                source = "File name"; return d;
            }
            catch { }
        }
        return null;
    }
}

class Photo
{
    public FileInfo File; public DateTime? Taken; public string Source; public string Status;
    public bool Ticked;   // kept here (not only in the list) so sorting or filtering doesn't lose what the user ticked
    public TimeSpan Duration;   // videos only: how long the recording is
    public DateTimeOffset? TakenThere;   // set when taken in another time zone than this PC's: the local clock time there
    public bool Manual;   // the date was set by the user ("Set date..." or "Use date from another file...")
    // Only a "last saved" date is known (e.g. an edited copy). The photo was taken at that time or earlier.
    public bool SavedDateOnly { get { return Source == Exif.SaveDate; } }
    // "Correct" = Date modified already matches the real date taken (cameras can differ by a second).
    // A video's file is usually saved when recording stops, so anything from start to end of recording counts as correct.
    // With only a "last saved" date, any earlier Date modified is fine too: the user may have set the real, earlier date.
    public bool Correct
    {
        get
        {
            if (!Taken.HasValue) return false;
            double s = (File.LastWriteTime - Taken.Value).TotalSeconds;
            if (SavedDateOnly) return s <= 2;
            return s >= -2 && s <= Duration.TotalSeconds + 2;
        }
    }
    public bool Fixable { get { return Taken.HasValue && !Correct; } }
    // The best known date taken. With only a "last saved" date, an earlier Date modified is closer to the truth
    // (it was set on purpose, e.g. with "Set date..."), so that one is used, e.g. for the folder's date.
    public DateTime BestDate
    {
        get { return SavedDateOnly && File.LastWriteTime < Taken.Value ? File.LastWriteTime : Taken.Value; }
    }
    public TimeSpan? Off { get { return Taken.HasValue ? (TimeSpan?)(File.LastWriteTime - Taken.Value).Duration() : null; } }
    public string StatusNow { get { return !Taken.HasValue ? "No date found" : Correct ? "Already correct" : "Needs fixing"; } }
}

// One file or folder date changed by "Apply dates", kept so it can be undone.
class Change
{
    public string Path; public bool IsFolder; public DateTime Created, Modified; public Photo Photo;
}

// Remembers the options and window size between sessions in %APPDATA%\Antedate\settings.ini.
class Settings
{
    static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Antedate", "settings.ini");
    readonly Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            if (File.Exists(FilePath))
                foreach (var line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) s.values[line.Substring(0, i).Trim()] = line.Substring(i + 1).Trim();
                }
        }
        catch { }
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllLines(FilePath, values.Select(kv => kv.Key + "=" + kv.Value));
        }
        catch { }
    }

    public string Get(string key) { string v; return values.TryGetValue(key, out v) ? v : null; }
    public bool Bool(string key, bool def) { var v = Get(key); return v == null ? def : v == "1"; }
    public int Int(string key, int def) { int n; return int.TryParse(Get(key), out n) ? n : def; }
    public void Set(string key, object v) { values[key] = v is bool ? ((bool)v ? "1" : "0") : Convert.ToString(v, CultureInfo.InvariantCulture); }
}

static class Native
{
    public static void SetListStyle(ListView list, int style, bool on)
    {
        SendMessage(list.Handle, 0x1036 /* LVM_SETEXTENDEDLISTVIEWSTYLE */, (IntPtr)style, (IntPtr)(on ? style : 0));
    }

    // The column header bar of a details list.
    public static IntPtr HeaderOf(ListView list)
    {
        return list.IsHandleCreated ? SendMessage(list.Handle, 0x101F /* LVM_GETHEADER */, IntPtr.Zero, IntPtr.Zero) : IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct HDITEM
    {
        public int mask, cxy; public IntPtr pszText, hbm; public int cchTextMax, fmt; public IntPtr lParam;
        public int iImage, iOrder; public uint type; public IntPtr pvFilter; public uint state;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref HDITEM l);

    // Shows the standard sort arrow in a ListView column header, like File Explorer.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LVGROUP
    {
        public int cbSize, mask; public IntPtr pszHeader; public int cchHeader; public IntPtr pszFooter; public int cchFooter;
        public int iGroupId, stateMask, state, uAlign;
        public IntPtr pszSubtitle; public int cchSubtitle; public IntPtr pszTask; public int cchTask;
        public IntPtr pszDescriptionTop; public int cchDescriptionTop; public IntPtr pszDescriptionBottom; public int cchDescriptionBottom;
        public int iTitleImage, iExtendedImage, iFirstItem, cItems; public IntPtr pszSubsetTitle; public int cchSubsetTitle;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref LVGROUP l);
    const int LVGS_COLLAPSED = 0x1;
    static readonly System.Reflection.PropertyInfo GroupId =
        typeof(ListViewGroup).GetProperty("ID", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

    // Opens or closes a group. WinForms has no setting for it, so this goes to Windows directly.
    // (Windows' own open/close arrow sits on the right; GroupListView draws one on the left instead, like Windows 11.)
    public static void SetGroupCollapsed(ListView list, ListViewGroup group, bool collapsed)
    {
        if (!list.IsHandleCreated || GroupId == null) return;
        var g = new LVGROUP { mask = 0x4 /* LVGF_STATE */, iGroupId = GroupIdOf(group),
                              stateMask = LVGS_COLLAPSED, state = collapsed ? LVGS_COLLAPSED : 0 };
        g.cbSize = Marshal.SizeOf(g);
        SendMessage(list.Handle, 0x1093 /* LVM_SETGROUPINFO */, (IntPtr)g.iGroupId, ref g);
    }

    public static int GroupIdOf(ListViewGroup group) { return GroupId == null ? -1 : (int)GroupId.GetValue(group, null); }

    // The rectangle of a group's header row, in the list's client coordinates.
    public static Rectangle GroupHeaderRect(ListView list, ListViewGroup group)
    {
        var r = new RECT { T = 1 /* LVGGR_HEADER */ };
        if (SendMessage(list.Handle, 0x1062 /* LVM_GETGROUPRECT */, (IntPtr)GroupIdOf(group), ref r) == IntPtr.Zero) return Rectangle.Empty;
        return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
    }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, ref RECT l);

    public static bool IsGroupCollapsed(ListView list, ListViewGroup group)
    {
        if (!list.IsHandleCreated || GroupId == null) return false;
        int id = GroupIdOf(group);
        return ((int)SendMessage(list.Handle, 0x105C /* LVM_GETGROUPSTATE */, (IntPtr)id, (IntPtr)LVGS_COLLAPSED) & LVGS_COLLAPSED) != 0;
    }

    public static void SetSortArrow(ListView list, int column, bool ascending)
    {
        if (!list.IsHandleCreated) return;
        IntPtr header = SendMessage(list.Handle, 0x101F /* LVM_GETHEADER */, IntPtr.Zero, IntPtr.Zero);
        for (int i = 0; i < list.Columns.Count; i++)
        {
            var item = new HDITEM { mask = 0x4 /* HDI_FORMAT */ };
            SendMessage(header, 0x120B /* HDM_GETITEMW */, (IntPtr)i, ref item);
            item.fmt &= ~(0x400 | 0x200);
            if (i == column) item.fmt |= ascending ? 0x400 /* HDF_SORTUP */ : 0x200 /* HDF_SORTDOWN */;
            SendMessage(header, 0x120C /* HDM_SETITEMW */, (IntPtr)i, ref item);
        }
    }
}

// Screen scaling. The app tells Windows it scales itself (see Main), so text stays sharp at 125%, 150% and so on.
// Every size in the layout is written for 100% and goes through S(), which turns it into pixels for this screen.
static class Dpi
{
    public static readonly float Scale = GetScale();

    static float GetScale()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
    }

    public static int S(int px) { return (int)Math.Round(px * Scale); }
    public static Size S(Size sz) { return new Size(S(sz.Width), S(sz.Height)); }
    public static Point S(Point pt) { return new Point(S(pt.X), S(pt.Y)); }
}

// The Windows folder picker (the one with "Select Folder"), which WinForms on .NET Framework does not have.
static class FolderPicker
{
    [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] class FileOpenDialogCoClass { }

    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes();        // not used; listed to keep the order Windows expects
        void SetFileTypeIndex();
        void GetFileTypeIndex();
        void Advise();
        void Unadvise();
        void SetOptions(uint fos);
        uint GetOptions();
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder();
        void GetCurrentSelection();
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        IShellItem GetResult();
        void AddPlace();
        void SetDefaultExtension();
        void Close(int hr);
        void SetClientGuid();
        void ClearClientData();
        void SetFilter();
        IShellItemArray GetResults();
        void GetSelectedItems();
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        [return: MarshalAs(UnmanagedType.LPWStr)] string GetDisplayName(uint sigdn);
        void GetAttributes();
        void Compare();
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemArray
    {
        void BindToHandler();
        void GetPropertyStore();
        void GetPropertyDescriptionList();
        void GetAttributes();
        uint GetCount();
        IShellItem GetItemAt(uint index);
        void EnumItems();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, [MarshalAs(UnmanagedType.LPStruct)] Guid iid,
                                                   [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

    const uint FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40, FOS_ALLOWMULTISELECT = 0x200, FOS_PATHMUSTEXIST = 0x800;
    const uint SIGDN_FILESYSPATH = 0x80058000;

    // Returns the chosen folders, or an empty array if the user cancelled. Several folders can be picked at once.
    public static string[] Show(IWin32Window owner, string title, string startFolder)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogCoClass();
        try
        {
            dialog.SetOptions(dialog.GetOptions() | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_ALLOWMULTISELECT | FOS_PATHMUSTEXIST);
            dialog.SetTitle(title);
            if (startFolder != null && Directory.Exists(startFolder))
            {
                try
                {
                    IShellItem folder;
                    SHCreateItemFromParsingName(startFolder, IntPtr.Zero, typeof(IShellItem).GUID, out folder);
                    dialog.SetFolder(folder);
                }
                catch { }   // just opens somewhere else
            }
            if (dialog.Show(owner == null ? IntPtr.Zero : owner.Handle) != 0) return new string[0];   // cancelled
            var results = dialog.GetResults();
            var paths = new List<string>();
            for (uint i = 0; i < results.GetCount(); i++)
            {
                try { paths.Add(results.GetItemAt(i).GetDisplayName(SIGDN_FILESYSPATH)); } catch { }   // e.g. a phone that is not a real folder
            }
            return paths.ToArray();
        }
        finally { Marshal.ReleaseComObject(dialog); }
    }
}

// Windows message dialogs (TaskDialog): a bold headline with the details under it, as in Windows 11's own messages.
static class Dialogs
{
    [DllImport("comctl32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void TaskDialog(IntPtr owner, IntPtr instance, string title, string headline, string details,
                                  int buttons, IntPtr icon, out int pressed);

    static readonly IntPtr WarningIcon = (IntPtr)0xFFFF, InfoIcon = (IntPtr)0xFFFD;   // TD_WARNING_ICON, TD_INFORMATION_ICON

    public static void Warning(IWin32Window owner, string headline, string details) { Show(owner, headline, details, WarningIcon, MessageBoxIcon.Warning); }
    public static void Info(IWin32Window owner, string headline, string details) { Show(owner, headline, details, InfoIcon, MessageBoxIcon.Information); }

    static void Show(IWin32Window owner, string headline, string details, IntPtr icon, MessageBoxIcon fallbackIcon)
    {
        try
        {
            int pressed;
            TaskDialog(owner == null ? IntPtr.Zero : owner.Handle, IntPtr.Zero, "Antedate", headline, details, 1 /* OK */, icon, out pressed);
        }
        catch (EntryPointNotFoundException)   // only without the current Windows controls; never on Windows 10/11 with the manifest
        {
            MessageBox.Show(owner, headline + (string.IsNullOrEmpty(details) ? "" : "\r\n\r\n" + details), "Antedate", MessageBoxButtons.OK, fallbackIcon);
        }
    }
}

// Shows reading progress on the app's taskbar button, the way File Explorer does while copying.
static class Taskbar
{
    [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090")] class TaskbarListCoClass { }

    [ComImport, Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);       // not used; listed to keep the order Windows expects
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong done, ulong total);
        void SetProgressState(IntPtr hwnd, int state);
    }

    static ITaskbarList3 list;
    static bool failed;

    static ITaskbarList3 List
    {
        get
        {
            if (list == null && !failed)
            {
                try { list = (ITaskbarList3)new TaskbarListCoClass(); list.HrInit(); }
                catch { list = null; failed = true; }
            }
            return list;
        }
    }

    public static void Progress(Form form, int done, int total)
    {
        if (List == null || !form.IsHandleCreated) return;
        try { List.SetProgressState(form.Handle, 2 /* TBPF_NORMAL */); List.SetProgressValue(form.Handle, (ulong)done, (ulong)Math.Max(1, total)); } catch { }
    }

    public static void Clear(Form form)
    {
        if (List == null || !form.IsHandleCreated) return;
        try { List.SetProgressState(form.Handle, 0 /* TBPF_NOPROGRESS */); } catch { }
    }
}

// Every colour the app uses, for the light and the dark look. The light values are the ones the app always had.
class Palette
{
    public bool Dark;
    public Color Window, Header, Text, SubText, Border, DropBack, Faded, Good, Bad, Link, ListBack, ListText;
    public Color AccentFill, OnAccent, AccentDisabled, OnAccentDisabled; public float AccentBottomShade;
    public Color BtnFill, BtnHover, BtnDown, BtnDisabled, BtnEdge, BtnBottom, BtnText, BtnTextDown, BtnTextDisabled;
    public Color SubtleHover, SubtleDown, FocusRing;
    public Color GroupText, GroupLine, GroupCount, GroupArrow;
}

// Windows 11 look: its font, the accent colour the user picked in Settings > Personalization > Colors,
// and light or dark. "System" follows the Windows setting (Settings > Personalization > Colors > Choose your mode).
static class Theme
{
    public enum Mode { System, Light, Dark }

    // Segoe UI Variable is the Windows 11 font; Windows 10 does not have it, so Segoe UI is used there.
    static readonly bool HasVariable = FontFamily.Families.Any(f => f.Name == "Segoe UI Variable Text");
    public static Font Text(float size) { return new Font(HasVariable ? "Segoe UI Variable Text" : "Segoe UI", size); }
    public static Font TextSemibold(float size) { return new Font(HasVariable ? "Segoe UI Variable Text Semibold" : "Segoe UI Semibold", size); }
    public static Font Title(float size) { return new Font(HasVariable ? "Segoe UI Variable Display Semib" : "Segoe UI Semibold", size); }

    public static Mode Choice = Mode.System;
    public static Palette Current = MakeLight();

    // The palette for the current choice. Called again when the choice or the Windows setting changes.
    public static Palette Resolve()
    {
        bool dark = Choice == Mode.Dark || (Choice == Mode.System && SystemIsDark());
        Current = dark ? MakeDark() : MakeLight();
        return Current;
    }

    public static bool SystemIsDark()
    {
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return key != null && key.GetValue("AppsUseLightTheme") is int && (int)key.GetValue("AppsUseLightTheme") == 0;
        }
        catch { return false; }
    }

    // The accent palette Windows keeps: 0 = lightest ... 6 = darkest. Windows 11 fills accent buttons with
    // shade 4 ("Dark 1", #0067C0 for the default blue) in light mode and shade 1 ("Light 2", #4CC2FF) in dark mode.
    static Color AccentShade(int index, Color fallback)
    {
        try
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent"))
            {
                var palette = key == null ? null : key.GetValue("AccentPalette") as byte[];
                if (palette != null && palette.Length >= index * 4 + 3)
                    return Color.FromArgb(palette[index * 4], palette[index * 4 + 1], palette[index * 4 + 2]);
            }
        }
        catch { }
        return fallback;
    }

    static Palette MakeLight()
    {
        var accent = AccentShade(4, Color.FromArgb(0, 103, 192));
        return new Palette
        {
            Dark = false,
            Window = Color.White, Header = Color.FromArgb(248, 248, 248), Text = SystemColors.ControlText, SubText = Color.DimGray,
            Border = Color.FromArgb(224, 224, 224), DropBack = Color.FromArgb(235, 243, 252), Faded = Color.Gray,
            Good = Color.SeaGreen, Bad = Color.Firebrick, Link = accent, ListBack = SystemColors.Window, ListText = SystemColors.WindowText,
            AccentFill = accent, OnAccent = Color.White, AccentDisabled = Color.FromArgb(200, 200, 200), OnAccentDisabled = Color.White, AccentBottomShade = 0.25f,
            BtnFill = Color.FromArgb(251, 251, 251), BtnHover = Color.FromArgb(246, 246, 246), BtnDown = Color.FromArgb(245, 245, 245),
            BtnDisabled = Color.FromArgb(249, 249, 249), BtnEdge = Color.FromArgb(229, 229, 229), BtnBottom = Color.FromArgb(204, 204, 204),
            BtnText = Color.FromArgb(26, 26, 26), BtnTextDown = Color.FromArgb(93, 93, 93), BtnTextDisabled = Color.FromArgb(160, 160, 160),
            SubtleHover = Color.FromArgb(240, 240, 240), SubtleDown = Color.FromArgb(245, 245, 245), FocusRing = Color.FromArgb(26, 26, 26),
            GroupText = Color.FromArgb(0, 51, 153), GroupLine = Color.FromArgb(178, 193, 224), GroupCount = Color.FromArgb(110, 110, 110), GroupArrow = Color.FromArgb(96, 96, 96),
        };
    }

    // Windows 11's dark colours (the same values its own apps use).
    static Palette MakeDark()
    {
        var accent = AccentShade(1, Color.FromArgb(76, 194, 255));
        var window = Color.FromArgb(32, 32, 32);
        return new Palette
        {
            Dark = true,
            Window = window, Header = Color.FromArgb(28, 28, 28), Text = Color.White, SubText = Color.FromArgb(178, 178, 178),
            Border = Color.FromArgb(58, 58, 58), DropBack = Over(window, accent, 0.12f), Faded = Color.FromArgb(140, 140, 140),
            Good = Color.FromArgb(108, 203, 95), Bad = Color.FromArgb(255, 153, 164), Link = accent, ListBack = window, ListText = Color.White,
            AccentFill = accent, OnAccent = Color.Black, AccentDisabled = Color.FromArgb(67, 67, 67), OnAccentDisabled = Color.FromArgb(135, 135, 135), AccentBottomShade = 0.14f,
            BtnFill = Color.FromArgb(45, 45, 45), BtnHover = Color.FromArgb(50, 50, 50), BtnDown = Color.FromArgb(39, 39, 39),
            BtnDisabled = Color.FromArgb(41, 41, 41), BtnEdge = Color.FromArgb(56, 56, 56), BtnBottom = Color.FromArgb(48, 48, 48),
            BtnText = Color.White, BtnTextDown = Color.FromArgb(207, 207, 207), BtnTextDisabled = Color.FromArgb(120, 120, 120),
            SubtleHover = Color.FromArgb(50, 50, 50), SubtleDown = Color.FromArgb(42, 42, 42), FocusRing = Color.White,
            GroupText = Color.FromArgb(153, 204, 255), GroupLine = Color.FromArgb(62, 68, 82), GroupCount = Color.FromArgb(160, 160, 160), GroupArrow = Color.FromArgb(200, 200, 200),
        };
    }

    // The colour you get by laying `top` over `back` at the given opacity.
    public static Color Over(Color back, Color top, float opacity)
    {
        return Color.FromArgb((int)Math.Round(back.R + (top.R - back.R) * opacity),
                              (int)Math.Round(back.G + (top.G - back.G) * opacity),
                              (int)Math.Round(back.B + (top.B - back.B) * opacity));
    }

    // Dark title bar, dark scroll bars and so on: the parts Windows draws itself.
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

    public static void TitleBar(Form form, bool dark)
    {
        if (!form.IsHandleCreated) return;
        int on = dark ? 1 : 0;
        try { DwmSetWindowAttribute(form.Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref on, 4); } catch { }
    }

    // `theme` null puts back the look Windows gives the control by default.
    public static void Native(IntPtr hwnd, string theme)
    {
        if (hwnd == IntPtr.Zero) return;
        try { SetWindowTheme(hwnd, theme, null); } catch { }
    }
}

// Menus in dark mode. In light mode menus keep the standard Windows Forms look.
class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    class Colors : ProfessionalColorTable
    {
        static readonly Color Back = Color.FromArgb(44, 44, 44), Hover = Color.FromArgb(61, 61, 61), Line = Color.FromArgb(70, 70, 70);
        public override Color ToolStripDropDownBackground { get { return Back; } }
        public override Color ImageMarginGradientBegin { get { return Back; } }
        public override Color ImageMarginGradientMiddle { get { return Back; } }
        public override Color ImageMarginGradientEnd { get { return Back; } }
        public override Color MenuBorder { get { return Line; } }
        public override Color MenuItemBorder { get { return Hover; } }
        public override Color MenuItemSelected { get { return Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return Hover; } }
        public override Color SeparatorDark { get { return Line; } }
        public override Color SeparatorLight { get { return Back; } }
        public override Color CheckBackground { get { return Back; } }
        public override Color CheckSelectedBackground { get { return Hover; } }
        public override Color CheckPressedBackground { get { return Hover; } }
        public override Color ButtonSelectedBorder { get { return Hover; } }
    }

    public DarkMenuRenderer() : base(new Colors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? Color.FromArgb(120, 120, 120) : e.Item is ToolStripLabel ? Color.FromArgb(178, 178, 178) : Color.White;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Color.White; base.OnRenderArrow(e); }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        using (var tick = Icons.Draw("\uE73E", Color.White, 12))
            if (tick != null)
                e.Graphics.DrawImage(tick, e.ImageRectangle.X + (e.ImageRectangle.Width - tick.Width) / 2,
                                     e.ImageRectangle.Y + (e.ImageRectangle.Height - tick.Height) / 2, tick.Width, tick.Height);
    }
}

// A Windows 11 button: rounded corners, a light fill with a slightly darker bottom edge, and a fill that
// changes a little on hover and press. Accent buttons are filled with the user's accent colour.
// Subtle buttons (like File Explorer's command bar) have no fill or border until the mouse is over them.
// An optional icon sits `Pad` px from the left with the text `Gap` px after it; without one the text is centred.
class FluentButton : Button
{
    public bool Primary, Subtle;
    public string Glyph, Label;
    public int Pad, Gap;
    bool hover, down;
    readonly Dictionary<Color, Bitmap> icons = new Dictionary<Color, Bitmap>();

    // The icon in a given colour, drawn once per colour.
    public Bitmap IconIn(Color color)
    {
        if (Glyph == null) return null;
        Bitmap bmp;
        if (!icons.TryGetValue(color, out bmp)) icons[color] = bmp = Icons.Draw(Glyph, color);
        return bmp;
    }

    public FluentButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { hover = down = false; Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    static System.Drawing.Drawing2D.GraphicsPath Rounded(RectangleF r, float radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        float d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var back = Parent != null ? Parent.BackColor : Color.White;
        g.Clear(back);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        // Colours from Windows 11's own buttons.
        var pal = Theme.Current;
        Color fill, edge, bottomEdge, text;
        if (Primary)
        {
            fill = !Enabled ? pal.AccentDisabled
                 : down ? Theme.Over(back, pal.AccentFill, 0.8f)
                 : hover ? Theme.Over(back, pal.AccentFill, 0.9f)
                 : pal.AccentFill;
            edge = fill;
            bottomEdge = Enabled && !down ? Theme.Over(fill, Color.Black, pal.AccentBottomShade) : fill;
            text = !Enabled ? pal.OnAccentDisabled : down ? Theme.Over(fill, pal.OnAccent, 0.8f) : pal.OnAccent;
        }
        else if (Subtle)
        {
            fill = !Enabled ? back : down ? pal.SubtleDown : hover ? pal.SubtleHover : back;
            edge = bottomEdge = fill;
            text = !Enabled ? pal.BtnTextDisabled : down ? pal.BtnTextDown : pal.BtnText;
        }
        else
        {
            fill = !Enabled ? pal.BtnDisabled : down ? pal.BtnDown : hover ? pal.BtnHover : pal.BtnFill;
            edge = pal.BtnEdge;
            bottomEdge = Enabled && !down ? pal.BtnBottom : edge;
            text = !Enabled ? pal.BtnTextDisabled : down ? pal.BtnTextDown : pal.BtnText;
        }

        float radius = Dpi.S(4);
        var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        using (var path = Rounded(r, radius))
        {
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            // The border is drawn twice: all round in the edge colour, then the bottom in the darker one,
            // which gives Windows 11's slightly raised look.
            using (var pen = new Pen(bottomEdge)) g.DrawPath(pen, path);
            var clip = g.Clip;
            g.SetClip(new RectangleF(0, 0, Width, Height - radius));
            using (var pen = new Pen(edge)) g.DrawPath(pen, path);
            g.Clip = clip;
        }

        // Keyboard focus: the Windows 11 focus ring, only when moving around with the keyboard.
        if (Focused && ShowFocusCues)
            using (var path = Rounded(new RectangleF(1.5f, 1.5f, Width - 4, Height - 4), Math.Max(1, radius - 1)))
            using (var pen = new Pen(pal.FocusRing, Math.Max(1, Dpi.S(2) / 2f)))
                g.DrawPath(pen, path);

        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        if (Glyph != null || Label != null)
        {
            var img = IconIn(Enabled ? pal.BtnText : pal.BtnTextDisabled);
            int iconW = 0;
            if (img != null) { g.DrawImage(img, Pad, (Height - img.Height) / 2, img.Width, img.Height); iconW = img.Width + Gap; }
            TextRenderer.DrawText(g, Label ?? "", Font, new Rectangle(Pad + iconW, 0, Width - Pad - iconW, Height), text, fill, flags | TextFormatFlags.Left);
        }
        else
            TextRenderer.DrawText(g, Text, Font, new Rectangle(0, 0, Width, Height), text, fill, flags | TextFormatFlags.HorizontalCenter);
    }
}

// A tick box that looks like Windows 11's in dark mode. In light mode it is the standard Windows one, untouched;
// in dark mode Windows still draws it (so the text stays exactly where it is) and only the box is painted over.
class FluentCheckBox : CheckBox
{
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var pal = Theme.Current;
        if (!pal.Dark) return;
        var g = e.Graphics;
        int size = Dpi.S(13);
        var box = new Rectangle(0, (Height - size) / 2, size, size);
        using (var back = new SolidBrush(Parent != null ? Parent.BackColor : BackColor))
            g.FillRectangle(back, Rectangle.Inflate(box, 1, 1));
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        bool on = CheckState != CheckState.Unchecked;
        float radius = Dpi.S(3);
        var r = new RectangleF(box.X + 0.5f, box.Y + 0.5f, box.Width - 1, box.Height - 1);
        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
        {
            float d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            // Windows 11 dark: an outlined box when empty, filled with the accent colour when ticked.
            var fill = !on ? Color.FromArgb(29, 29, 29) : Enabled ? pal.AccentFill : pal.AccentDisabled;
            var edge = !on ? (Enabled ? Color.FromArgb(155, 155, 155) : Color.FromArgb(93, 93, 93)) : fill;
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            using (var pen = new Pen(edge)) g.DrawPath(pen, path);
        }
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        var mark = Enabled ? pal.OnAccent : pal.OnAccentDisabled;
        if (CheckState == CheckState.Checked)
        {
            using (var tick = Icons.Draw("\uE73E", mark, 10))
                if (tick != null) g.DrawImage(tick, box.X + (box.Width - tick.Width) / 2, box.Y + (box.Height - tick.Height) / 2, tick.Width, tick.Height);
        }
        else if (CheckState == CheckState.Indeterminate)
            using (var b = new SolidBrush(mark))
                g.FillRectangle(b, box.X + Dpi.S(3), box.Y + box.Height / 2 - Dpi.S(1), box.Width - Dpi.S(6), Math.Max(1, Dpi.S(2)));
    }
}

// Small button icons drawn from the Windows icon font, so they match File Explorer.
static class Icons
{
    public const string NewFolder = "\uE8F4", AddFile = "\uE7C3", Delete = "\uE74D", Settings = "\uE713";
    static readonly string FontName = new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" }
        .FirstOrDefault(n => FontFamily.Families.Any(f => f.Name == n));

    // Draws the glyph's visible outline, cropped to its own width and centred vertically in a 16 px tall image.
    // Cropping means the image starts exactly where the icon starts, so every button can put its icon
    // the same distance from its left edge, whatever the shape of the glyph.
    public static Bitmap Draw(string glyph, Color color, int size = 16)
    {
        if (FontName == null) return null;
        size = Dpi.S(size);
        using (var family = new FontFamily(FontName))
        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
        {
            path.AddString(glyph, family, (int)FontStyle.Regular, size, PointF.Empty, StringFormat.GenericTypographic);
            var r = path.GetBounds();
            // All icons fit the same 14 px box; the bin is tall and narrow, so it gets a little less to look the same size.
            float fit = glyph == Delete ? size - 3 : size - 2;
            float scale = fit / Math.Max(r.Width, r.Height);
            int w = (int)Math.Ceiling(r.Width * scale);
            var bmp = new Bitmap(w, size);
            using (var m = new System.Drawing.Drawing2D.Matrix())
            {
                m.Translate(0, size / 2f);
                m.Scale(scale, scale);
                m.Translate(-r.X, -(r.Y + r.Height / 2));
                path.Transform(m);
            }
            using (var g = Graphics.FromImage(bmp))
            using (var b = new SolidBrush(color))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.FillPath(b, path);
            }
            return bmp;
        }
    }
}

// A ListView whose group headers look like Windows 11 File Explorer's: an open/close arrow on the left,
// then the folder name and file count, then a thin line. Clicking anywhere on a header opens or closes it.
// Windows draws the arrow on the right, so the headers are drawn here instead.
class GroupListView : ListView
{
    // Colours: Theme.Current.Group* (in light mode, the colours Windows uses for group headers).

    // NMHDR is its own struct so it is padded the way Windows pads it (24 bytes on 64-bit), keeping the fields after it in place.
    [StructLayout(LayoutKind.Sequential)]
    struct NMHDR { public IntPtr hwndFrom, idFrom; public int code; }

    [StructLayout(LayoutKind.Sequential)]
    struct NMLVCUSTOMDRAW
    {
        public NMHDR hdr;
        public int dwDrawStage; public IntPtr hdc; public Native.RECT rc; public IntPtr dwItemSpec; public int uItemState; public IntPtr lItemlParam;
        public int clrText, clrTextBk, iSubItem, dwItemType, clrFace, iIconEffect, iIconPhase, iPartId, iStateId;
        public Native.RECT rcText; public int uAlign;
    }

    [DllImport("gdi32.dll")] static extern int SetTextColor(IntPtr hdc, int color);

    ListViewGroup GroupById(int id) { return Groups.Cast<ListViewGroup>().FirstOrDefault(g => Native.GroupIdOf(g) == id); }

    ListViewGroup HeaderAt(Point p)
    {
        if (!ShowGroups) return null;
        return Groups.Cast<ListViewGroup>().FirstOrDefault(g => Native.GroupHeaderRect(this, g).Contains(p));
    }

    protected override void WndProc(ref Message m)
    {
        const int OCM_NOTIFY = 0x204E, NM_CUSTOMDRAW = -12, CDDS_PREPAINT = 0x1, CDDS_ITEMPREPAINT = 0x10001, LVCDI_GROUP = 1, CDRF_SKIPDEFAULT = 4;
        if (m.Msg == OCM_NOTIFY && ShowGroups)
        {
            var hdr = (NMLVCUSTOMDRAW)Marshal.PtrToStructure(m.LParam, typeof(NMLVCUSTOMDRAW));
            if (hdr.hdr.code == NM_CUSTOMDRAW && hdr.dwItemType == LVCDI_GROUP
                && (hdr.dwDrawStage == CDDS_PREPAINT || hdr.dwDrawStage == CDDS_ITEMPREPAINT))
            {
                var g = GroupById((int)hdr.dwItemSpec);
                if (g != null)
                {
                    using (var gr = Graphics.FromHdc(hdr.hdc)) DrawHeader(gr, g, Native.GroupHeaderRect(this, g));
                    m.Result = (IntPtr)CDRF_SKIPDEFAULT;
                    return;
                }
            }
        }
        // Dark mode: Windows draws the column headers dark but keeps their text dark too, so the text colour is set here.
        const int WM_NOTIFY = 0x4E, CDRF_NOTIFYITEMDRAW = 0x20;
        if (m.Msg == WM_NOTIFY && Theme.Current.Dark && IsHandleCreated)
        {
            var nm = (NMLVCUSTOMDRAW)Marshal.PtrToStructure(m.LParam, typeof(NMLVCUSTOMDRAW));
            if (nm.hdr.code == NM_CUSTOMDRAW && nm.hdr.hwndFrom == Native.HeaderOf(this))
            {
                if (nm.dwDrawStage == CDDS_PREPAINT) { m.Result = (IntPtr)CDRF_NOTIFYITEMDRAW; return; }
                if (nm.dwDrawStage == CDDS_ITEMPREPAINT)
                {
                    SetTextColor(nm.hdc, ColorTranslator.ToWin32(Color.FromArgb(222, 222, 222)));
                    m.Result = IntPtr.Zero;
                    return;
                }
            }
        }
        // Dark mode: the list clears its own background. When Windows does it with the dark list style,
        // it also draws a line between every column, which File Explorer does not have.
        const int WM_ERASEBKGND = 0x14;
        if (m.Msg == WM_ERASEBKGND && Theme.Current.Dark)
        {
            using (var g = Graphics.FromHdc(m.WParam)) using (var back = new SolidBrush(BackColor)) g.FillRectangle(back, ClientRectangle);
            m.Result = (IntPtr)1;
            return;
        }
        // A click on a header opens or closes that folder instead of selecting its files.
        const int WM_LBUTTONDOWN = 0x201, WM_LBUTTONDBLCLK = 0x203;
        if (m.Msg == WM_LBUTTONDOWN || m.Msg == WM_LBUTTONDBLCLK)
        {
            long lp = (long)m.LParam;
            var p = new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
            var g = HeaderAt(p);
            if (g != null)
            {
                Native.SetGroupCollapsed(this, g, !Native.IsGroupCollapsed(this, g));
                Focus();
                return;
            }
        }
        base.WndProc(ref m);
    }

    void DrawHeader(Graphics gr, ListViewGroup g, Rectangle r)
    {
        if (r.IsEmpty) return;
        using (var back = new SolidBrush(BackColor)) gr.FillRectangle(back, r);
        bool closed = Native.IsGroupCollapsed(this, g);
        // The arrow is centred over the rows' tick boxes and the name starts where the file names start.
        int mid = r.Top + r.Height / 2, x = r.Left + Dpi.S(5);
        // Chevron: pointing right when closed, down when open, as in File Explorer.
        using (var arrow = Icons.Draw(closed ? "\uE76C" : "\uE70D", Theme.Current.GroupArrow, 10))
            if (arrow != null) gr.DrawImage(arrow, x + (Dpi.S(10) - arrow.Width) / 2, mid - arrow.Height / 2, arrow.Width, arrow.Height);
        x = r.Left + Dpi.S(23);
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
        string name = g.Header, count = g.Tag is int ? "(" + (int)g.Tag + ")" : "";
        int nameW = TextRenderer.MeasureText(gr, name, Font, Size.Empty, flags).Width;
        TextRenderer.DrawText(gr, name, Font, new Rectangle(x, r.Top, nameW + 2, r.Height), Theme.Current.GroupText, flags);
        x += nameW + Dpi.S(6);
        int countW = TextRenderer.MeasureText(gr, count, Font, Size.Empty, flags).Width;
        TextRenderer.DrawText(gr, count, Font, new Rectangle(x, r.Top, countW + 2, r.Height), Theme.Current.GroupCount, flags);
        x += countW + Dpi.S(10);
        if (x < r.Right - Dpi.S(8))
            using (var pen = new Pen(Theme.Current.GroupLine)) gr.DrawLine(pen, x, mid, r.Right - Dpi.S(8), mid);
    }
}

class MainForm : Form
{
    const string Fmt = "dd MMM yyyy   HH:mm";
    const int ColName = 0, ColModified = 1, ColTaken = 2, ColOff = 3, ColSource = 4, ColStatus = 5;

    readonly List<Photo> photos = new List<Photo>();
    readonly HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly Settings settings = Settings.Load();
    List<Change> lastChanges;   // what the last "Apply dates" changed, for Undo
    int sortCol = -1; bool sortAsc = true;
    bool filling, busy, dragging;
    string lastFolder;
    // What the user added: folders, and files picked or dropped one by one. Turning "Include subfolders"
    // on or off adds or removes the photos in these folders' subfolders without adding the folders again.
    readonly HashSet<string> addedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> addedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> closedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // folder groups the user closed

    ListView list; Label status, emptyText; LinkLabel emptyLink; Panel emptyPanel, border, footer;
    CheckBox chkSub, chkCreated, chkFolders, chkAll; ComboBox cboShow; Button btnApply, btnUndo, btnAddFolder, btnAddPhotos, btnClear;
    ProgressBar progress;

    Panel header, inner; Label title, sub, showLabel; Button btnSettings; ContextMenuStrip settingsMenu;
    bool statusGood;   // the footer shows a result (green) rather than the usual counts

    public MainForm(string[] args)
    {
        Text = "Antedate";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Font = Theme.Text(9.75f);
        Size = Dpi.S(new Size(1000, 620)); MinimumSize = Dpi.S(new Size(900, 460));
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;

        // Header
        header = new Panel { Dock = DockStyle.Top, Height = Dpi.S(74) };
        title = new Label { Text = "Antedate", Font = Theme.Title(15f), AutoSize = true, Location = Dpi.S(new Point(16, 10)) };
        sub = new Label { Text = "Sets the \"Date modified\" of photos and videos to the date they were really taken, so they sort into the right day in File Explorer.",
                          AutoSize = true, Location = Dpi.S(new Point(18, 44)) };
        // Settings (the app theme) at the top right, as in Windows 11 apps.
        btnSettings = MakeButton("", 32, false, (s, e) => settingsMenu.Show(btnSettings, new Point(btnSettings.Width - settingsMenu.Width, btnSettings.Height)), Icons.Settings);
        btnSettings.AccessibleName = "Settings";
        new ToolTip().SetToolTip(btnSettings, "Settings");
        settingsMenu = MakeSettingsMenu();
        header.Controls.Add(title); header.Controls.Add(sub); header.Controls.Add(btnSettings);
        header.Resize += (s, e) => btnSettings.Location = new Point(header.ClientSize.Width - Dpi.S(12) - btnSettings.Width, title.Top + title.Height / 2 - btnSettings.Height / 2);

        // Toolbar: what goes into the list on the left, how the list is shown on the right.
        // Everything sits on a 12 px outer edge (the same as the list), with 8 px between buttons.
        int edge = Dpi.S(12), top = Dpi.S(10), gap = Dpi.S(8);
        var bar = new Panel { Dock = DockStyle.Top, Height = Dpi.S(52) };
        btnAddFolder = MakeButton("Add folder...", 0, false, (s, e) => PickFolder(), Icons.NewFolder);
        btnAddPhotos = MakeButton("Add files...", 0, false, (s, e) => PickFiles(), Icons.AddFile);
        chkSub = new FluentCheckBox { Text = "Include subfolders", AutoSize = true };
        showLabel = new Label { Text = "Show:", AutoSize = true };
        cboShow = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = Dpi.S(190) };
        cboShow.Items.AddRange(new object[] { "Files with wrong dates", "All files" });
        cboShow.SelectedIndex = 0;
        bar.Controls.AddRange(new Control[] { btnAddFolder, btnAddPhotos, chkSub, showLabel, cboShow });
        Action layoutBar = () =>
        {
            int mid = top + btnAddFolder.Height / 2;   // vertical centre of the buttons
            btnAddFolder.Location = new Point(edge, top);
            btnAddPhotos.Location = new Point(btnAddFolder.Right + gap, top);
            chkSub.Location = new Point(btnAddPhotos.Right + Dpi.S(16), mid - chkSub.Height / 2);
            cboShow.Location = new Point(bar.ClientSize.Width - edge - cboShow.Width, mid - cboShow.Height / 2);
            showLabel.Location = new Point(cboShow.Left - Dpi.S(6) - showLabel.Width, mid - showLabel.Height / 2);
        };
        // The drop-down and tick box settle their height only once shown, so lay out again when they do.
        bar.Resize += (s, e) => layoutBar();
        cboShow.SizeChanged += (s, e) => layoutBar();
        chkSub.SizeChanged += (s, e) => layoutBar();

        // List bar: what is ticked on the left, Clear list on the right, right above the list it empties.
        var listBar = new Panel { Dock = DockStyle.Top, Height = Dpi.S(40) };
        // Select all: ticked = all ticked, empty = none, filled square = some. Clicking ticks all, or unticks all if all are ticked.
        chkAll = new FluentCheckBox { Text = "Select all", AutoSize = true, ThreeState = true, AutoCheck = false };
        chkAll.Click += (s, e) => SetAll(chkAll.CheckState != CheckState.Checked);
        // Clear list only empties the list; files on disk are not touched.
        btnClear = MakeButton("Clear list", 0, false, (s, e) => { photos.Clear(); seen.Clear(); addedFolders.Clear(); addedFiles.Clear(); closedFolders.Clear(); ShowUndo(null); Fill(); }, Icons.Delete);
        new ToolTip().SetToolTip(btnClear, "Empty the list. Files on disk are not touched.");
        listBar.Controls.AddRange(new Control[] { chkAll, btnClear });
        listBar.Resize += (s, e) =>
        {
            btnClear.Location = new Point(listBar.ClientSize.Width - btnClear.Width, Dpi.S(2));
            chkAll.Location = new Point(Dpi.S(6), btnClear.Top + btnClear.Height / 2 - chkAll.Height / 2);
        };

        // List
        list = new GroupListView { Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true,
                              BorderStyle = BorderStyle.None, AllowDrop = true, ShowItemToolTips = true };
        SetDoubleBuffered(list, true);
        list.Columns.Add("Name", Dpi.S(250));
        list.Columns.Add("Current date modified", Dpi.S(165));
        list.Columns.Add("Real date taken", Dpi.S(165));
        list.Columns.Add("Off by", Dpi.S(90));
        list.Columns.Add("Found in", Dpi.S(130));
        list.Columns.Add("Status", Dpi.S(150));
        list.ItemChecked += OnItemChecked;
        list.ColumnClick += (s, e) =>
        {
            // Click a column to sort by it; click it again to reverse, like File Explorer.
            if (sortCol == e.Column) sortAsc = !sortAsc; else { sortCol = e.Column; sortAsc = true; }
            Fill();
        };
        list.DoubleClick += (s, e) => OpenSelected();
        list.KeyDown += OnListKeyDown;
        list.ContextMenuStrip = MakeContextMenu();

        // Empty state: a message plus one link for the next step.
        emptyPanel = new Panel { Dock = DockStyle.Fill, AllowDrop = true };
        emptyText = new Label { AutoSize = false, TextAlign = ContentAlignment.MiddleCenter, Font = Theme.Text(13f), AllowDrop = true };
        emptyLink = new LinkLabel { AutoSize = true, Font = Theme.Text(11f), AllowDrop = true };
        emptyPanel.Controls.Add(emptyText); emptyPanel.Controls.Add(emptyLink);
        emptyPanel.Resize += (s, e) => LayoutEmpty();

        var listHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Dpi.S(12), 0, Dpi.S(12), 0) };
        border = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1) };
        inner = new Panel { Dock = DockStyle.Fill };
        inner.Controls.Add(list); inner.Controls.Add(emptyPanel); emptyPanel.BringToFront();
        border.Controls.Add(inner); listHost.Controls.Add(border); listHost.Controls.Add(listBar);

        // Footer: what "Apply dates" changes, right next to the button.
        footer = new Panel { Dock = DockStyle.Bottom, Height = Dpi.S(62) };
        progress = new ProgressBar { Visible = false, Style = ProgressBarStyle.Continuous };
        status = new Label { AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        btnUndo = MakeButton("Undo", 80, false, (s, e) => Undo());
        btnUndo.Visible = false;
        chkCreated = new FluentCheckBox { Text = "Also change Date created", AutoSize = true };
        chkFolders = new FluentCheckBox { Text = "Also change folder dates", AutoSize = true };
        var tips = new ToolTip();
        tips.SetToolTip(chkCreated, "Sets each file's Date created to the date taken as well.");
        tips.SetToolTip(chkFolders, "Sets each folder's date to the newest date taken of the photos and videos inside it,\r\nso folders sort by when they were taken.");
        tips.SetToolTip(btnUndo, "Put back the dates from before the last \"Apply\".");
        btnApply = MakeButton("Apply dates", 180, true, (s, e) => Apply());
        footer.Controls.AddRange(new Control[] { progress, status, btnUndo, chkCreated, chkFolders, btnApply });
        footer.Resize += (s, e) => LayoutFooter();

        Controls.Add(listHost); Controls.Add(bar); Controls.Add(header); Controls.Add(footer);

        // Drag and drop: the list area lights up while files are dragged over it.
        DragEnter += (s, e) => e.Effect = CanDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += OnDrop;
        foreach (Control c in new Control[] { list, emptyPanel, emptyText, emptyLink })
        {
            c.DragEnter += (s, e) => { e.Effect = CanDrop(e) ? DragDropEffects.Copy : DragDropEffects.None; if (e.Effect != DragDropEffects.None) ShowDropTarget(true); };
            c.DragLeave += (s, e) => { if (!inner.RectangleToScreen(inner.ClientRectangle).Contains(Cursor.Position)) ShowDropTarget(false); };
            c.DragDrop += OnDrop;
        }

        LoadSettings();
        ApplyTheme();
        // The title bar, scroll bars and column headers can only be themed once they exist.
        HandleCreated += (s, e) => Theme.TitleBar(this, Theme.Current.Dark);
        list.HandleCreated += (s, e) => ApplyNative();
        cboShow.HandleCreated += (s, e) => ApplyNative();
        // "System" follows Windows when its light/dark setting or accent colour changes while the app is open.
        Microsoft.Win32.UserPreferenceChangedEventHandler onPrefs = (s, e) =>
        {
            if (e.Category == Microsoft.Win32.UserPreferenceCategory.General && IsHandleCreated) BeginInvoke((Action)ApplyTheme);
        };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += onPrefs;
        FormClosed += (s, e) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= onPrefs;
        cboShow.SelectedIndexChanged += (s, e) => Fill();
        chkSub.CheckedChanged += (s, e) => ApplySubfolderOption();
        chkFolders.CheckedChanged += (s, e) => UpdateStatus();
        FormClosing += (s, e) => SaveSettings();
        Shown += (s, e) => { if (args.Length > 0) AddPaths(args); };
        Fill();
    }

    Button MakeButton(string text, int width, bool primary, EventHandler click, string icon = null, bool subtle = true)
    {
        // Buttons in the main window other than Apply are subtle, like File Explorer's command bar; dialogs keep standard buttons.
        var b = new FluentButton { Text = text, Width = Dpi.S(width), Height = Dpi.S(32), Primary = primary, Subtle = !primary && subtle };
        if (primary) b.Font = Theme.TextSemibold(9.75f);
        if (icon != null)
        {
            // The icon starts exactly `Pad` px from the left edge, the text `Gap` px after the icon,
            // and the button is sized so the same `Pad` is left after the text.
            b.Pad = Dpi.S(14); b.Gap = Dpi.S(7); b.Glyph = icon;
            var img = b.IconIn(Theme.Current.BtnText);
            if (text == "")
            {
                // Icon only: a square button with the icon in the middle.
                b.Label = ""; b.Width = b.Height; b.Gap = 0;
                b.Pad = img == null ? 0 : (b.Width - img.Width) / 2;
                b.Click += click;
                return b;
            }
            int iconW = img == null ? 0 : img.Width + b.Gap;
            // The text is drawn once off screen to find where its ink really ends, so the space after the text
            // matches the space before the icon to the pixel (a font's own width can be a pixel off for letters like "t").
            var font = primary ? b.Font : Font;   // the font it will have once in the window
            int textW;
            using (var probe = new Bitmap(1, 1))
            using (var g = Graphics.FromImage(probe))
                textW = TextRenderer.MeasureText(g, text, font, Size.Empty, TextFormatFlags.NoPadding).Width;
            using (var probe = new Bitmap(textW + 20, b.Height))
            {
                using (var g = Graphics.FromImage(probe))
                {
                    g.Clear(Color.White);
                    TextRenderer.DrawText(g, text, font, new Rectangle(0, 0, probe.Width, probe.Height), Color.Black, Color.White,
                                          TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                }
                for (int x = probe.Width - 1; x >= 0; x--)
                {
                    bool ink = false;
                    for (int y = 0; y < probe.Height && !ink; y++) ink = probe.GetPixel(x, y).R < 250;
                    if (ink) { textW = x + 1; break; }
                }
            }
            b.Label = text; b.Text = ""; b.AccessibleName = text;
            b.Width = b.Pad + iconW + textW + b.Pad;
        }
        b.Click += click;
        return b;
    }

    // Settings menu: the app theme. System follows Windows; Light and Dark override it for this app.
    ContextMenuStrip MakeSettingsMenu()
    {
        // A small grey heading with a line under it, so it reads as a title and not as something to click.
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripLabel("THEME") { Font = Theme.TextSemibold(7.5f), ForeColor = SystemColors.GrayText, Margin = new Padding(0, Dpi.S(4), 0, 0) });
        menu.Items.Add(new ToolStripSeparator());
        foreach (Theme.Mode m in Enum.GetValues(typeof(Theme.Mode)))
        {
            var mode = m;
            menu.Items.Add(new ToolStripMenuItem(mode.ToString(), null, (s, e) => { Theme.Choice = mode; ApplyTheme(); }));
        }
        menu.Opening += (s, e) =>
        {
            foreach (var mi in menu.Items.OfType<ToolStripMenuItem>()) mi.Checked = mi.Text == Theme.Choice.ToString();
        };
        return menu;
    }

    // Puts the light or dark colours on everything. Light mode leaves controls with their standard Windows look.
    void ApplyTheme()
    {
        var pal = Theme.Resolve();
        bool dark = pal.Dark;
        Theme.TitleBar(this, dark);
        BackColor = pal.Window; ForeColor = pal.Text;
        header.BackColor = pal.Header; title.ForeColor = pal.Text; sub.ForeColor = pal.SubText;
        border.BackColor = dragging ? pal.Link : pal.Border;
        inner.BackColor = pal.ListBack;
        emptyLink.LinkColor = emptyLink.ActiveLinkColor = pal.Link;
        status.ForeColor = statusGood ? pal.Good : pal.SubText;

        if (dark)
        {
            list.BackColor = pal.ListBack; list.ForeColor = pal.ListText;
            cboShow.BackColor = pal.BtnFill; cboShow.ForeColor = pal.Text;
            progress.BackColor = pal.Window;
        }
        else
        {
            list.ResetBackColor(); list.ResetForeColor();
            cboShow.ResetBackColor(); cboShow.ResetForeColor();
            progress.ResetBackColor();
        }
        ApplyNative();
        foreach (var menu in new[] { settingsMenu, list.ContextMenuStrip })
        {
            if (dark) menu.Renderer = new DarkMenuRenderer();
            else menu.RenderMode = ToolStripRenderMode.ManagerRenderMode;
        }
        if (list.IsHandleCreated) Fill();   // row colours
        UpdateEmpty();
        Invalidate(true);
    }
    bool nativeDark;   // whether the Windows-drawn parts were switched to dark, so they are put back for light

    // Double buffering stops the list flickering; WinForms keeps the setting hidden, so it is set by name.
    static void SetDoubleBuffered(ListView lv, bool on)
    {
        typeof(Control).GetProperty("DoubleBuffered", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(lv, on, null);
        if (lv.IsHandleCreated)   // and tell Windows directly, in case WinForms does not pass the change on
            Native.SetListStyle(lv, 0x10000 /* LVS_EX_DOUBLEBUFFER */, on);
    }

    // The parts Windows draws itself: scroll bars, the column headers and the drop-down.
    void ApplyNative()
    {
        bool dark = Theme.Current.Dark;
        if (!dark && !nativeDark) return;   // never switched to dark: leave the standard look untouched
        if (list.IsHandleCreated)
        {
            // Dark scroll bars and selection come with Windows' dark list style. Its column lines only stay away
            // if the list draws straight to the screen (no double buffering) and clears its own background (see GroupListView).
            SetDoubleBuffered(list, !dark);
            Theme.Native(list.Handle, dark ? "DarkMode_Explorer" : null);
            Theme.Native(Native.HeaderOf(list), dark ? "DarkMode_ItemsView" : null);
            list.Invalidate();
        }
        if (cboShow.IsHandleCreated) Theme.Native(cboShow.Handle, dark ? "DarkMode_CFD" : null);
        nativeDark = dark;
    }

    ContextMenuStrip MakeContextMenu()
    {
        var menu = new ContextMenuStrip();
        var open = new ToolStripMenuItem("Open", null, (s, e) => OpenSelected()) { ShortcutKeyDisplayString = "Enter" };
        open.Font = new Font(menu.Font, FontStyle.Bold);   // default action, as in File Explorer
        var show = new ToolStripMenuItem("Show in File Explorer", null, (s, e) => ShowInExplorer());
        var setDate = new ToolStripMenuItem("Set date...", null, (s, e) => SetDateManually());
        var copyDate = new ToolStripMenuItem("Use date from another file...", null, (s, e) => UseDateFromFile());
        var reset = new ToolStripMenuItem("Reset to the file's own date", null, (s, e) => ResetDates());
        var remove = new ToolStripMenuItem("Remove from list", null, (s, e) => RemoveSelected()) { ShortcutKeyDisplayString = "Del" };
        menu.Items.AddRange(new ToolStripItem[] { open, show, new ToolStripSeparator(), setDate, copyDate, reset, new ToolStripSeparator(), remove });
        menu.Opening += (s, e) =>
        {
            int n = list.SelectedItems.Count;
            e.Cancel = n == 0 || busy;
            show.Enabled = open.Enabled = n == 1;
            reset.Visible = SelectedPhotos.Any(p => p.Manual);
            remove.Text = n > 1 ? "Remove " + n + " files from list" : "Remove from list";
        };
        return menu;
    }

    List<Photo> SelectedPhotos { get { return list.SelectedItems.Cast<ListViewItem>().Select(r => (Photo)r.Tag).ToList(); } }

    // Gives the selected files a date chosen by the user. Like any other date, it is written when "Apply" is clicked.
    void UseManualDate(List<Photo> targets, DateTime taken, DateTimeOffset? there, string source)
    {
        foreach (var ph in targets)
        {
            ph.Taken = taken; ph.TakenThere = there; ph.Source = source; ph.Manual = true;
            ph.Status = ph.StatusNow;
            ph.Ticked = ph.Fixable;
        }
        Fill();
        foreach (ListViewItem r in list.Items) r.Selected = targets.Contains((Photo)r.Tag);
    }

    void SetDateManually()
    {
        var targets = SelectedPhotos;
        if (targets.Count == 0) return;
        var first = targets[0];
        var start = first.Taken ?? first.File.LastWriteTime;
        using (var dlg = new Form
        {
            Text = "Set date", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false, BackColor = Theme.Current.Window, ForeColor = Theme.Current.Text,
            ClientSize = Dpi.S(new Size(380, 190)), Font = Font
        })
        {
            var what = new Label
            {
                AutoSize = false, Location = Dpi.S(new Point(16, 14)), Size = Dpi.S(new Size(350, 40)),
                Text = "When was " + (targets.Count == 1 ? first.File.Name : targets.Count + " files") + " taken?"
            };
            var date = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "dd MMMM yyyy", Location = Dpi.S(new Point(16, 58)), Width = Dpi.S(200), Value = start.Date };
            var time = new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm:ss", ShowUpDown = true, Location = Dpi.S(new Point(228, 58)), Width = Dpi.S(136), Value = start };
            var hint = new Label
            {
                AutoSize = false, Location = Dpi.S(new Point(16, 96)), Size = Dpi.S(new Size(350, 36)), ForeColor = Theme.Current.SubText,
                Text = "In this PC's time zone. The file gets this date when you click Apply."
            };
            var ok = MakeButton("OK", 90, true, (s, e) => dlg.DialogResult = DialogResult.OK);
            var cancel = MakeButton("Cancel", 90, false, (s, e) => dlg.DialogResult = DialogResult.Cancel, null, false);
            ok.Location = Dpi.S(new Point(176, 144)); cancel.Location = Dpi.S(new Point(274, 144));
            dlg.Controls.AddRange(new Control[] { what, date, time, hint, ok, cancel });
            dlg.AcceptButton = ok; dlg.CancelButton = cancel;
            dlg.HandleCreated += (s, e) => Theme.TitleBar(dlg, Theme.Current.Dark);
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            var t = date.Value.Date + time.Value.TimeOfDay;
            UseManualDate(targets, new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, t.Second), null, "Set by you");
        }
    }

    void UseDateFromFile()
    {
        var targets = SelectedPhotos;
        if (targets.Count == 0) return;
        using (var d = new OpenFileDialog { Filter = Exif.Filter, Title = "Choose a photo or video taken at the same time", InitialDirectory = targets[0].File.DirectoryName })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            string src; TimeSpan dur; DateTimeOffset? there;
            var t = Exif.Taken(d.FileName, out src, out dur, out there);
            if (!t.HasValue)
            {
                Dialogs.Info(this, "No date found in " + Path.GetFileName(d.FileName),
                             "Choose another photo or video, or use Set date... to type the date.");
                return;
            }
            UseManualDate(targets, t.Value, there, "From " + Path.GetFileName(d.FileName));
        }
    }

    // Goes back to the date read from the file itself.
    void ResetDates()
    {
        var targets = SelectedPhotos.Where(p => p.Manual).ToList();
        foreach (var ph in targets)
        {
            string src;
            ph.Taken = Exif.Taken(ph.File.FullName, out src, out ph.Duration, out ph.TakenThere);
            if (ph.TakenThere.HasValue) src += " (" + Zone.Describe(ph.TakenThere.Value) + ")";
            ph.Source = src; ph.Manual = false;
            ph.Status = ph.StatusNow;
            ph.Ticked = ph.Fixable;
        }
        Fill();
    }

    // ---------- Settings ----------

    void LoadSettings()
    {
        chkSub.Checked = settings.Bool("IncludeSubfolders", true);
        chkCreated.Checked = settings.Bool("ChangeDateCreated", false);
        chkFolders.Checked = settings.Bool("ChangeFolderDates", false);
        cboShow.SelectedIndex = settings.Int("Show", 0) == 1 ? 1 : 0;
        lastFolder = settings.Get("LastFolder");
        var mode = settings.Get("Theme");
        Theme.Choice = mode == "Light" ? Theme.Mode.Light : mode == "Dark" ? Theme.Mode.Dark : Theme.Mode.System;

        var r = new Rectangle(settings.Int("X", int.MinValue), settings.Int("Y", int.MinValue), settings.Int("Width", 0), settings.Int("Height", 0));
        if (r.X != int.MinValue && r.Width >= MinimumSize.Width && r.Height >= MinimumSize.Height
            && Screen.AllScreens.Any(sc => sc.WorkingArea.IntersectsWith(r)))
        {
            StartPosition = FormStartPosition.Manual;
            Bounds = r;
        }
        if (settings.Bool("Maximized", false)) WindowState = FormWindowState.Maximized;
    }

    void SaveSettings()
    {
        settings.Set("IncludeSubfolders", chkSub.Checked);
        settings.Set("ChangeDateCreated", chkCreated.Checked);
        settings.Set("ChangeFolderDates", chkFolders.Checked);
        settings.Set("Show", cboShow.SelectedIndex);
        if (lastFolder != null) settings.Set("LastFolder", lastFolder);
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        settings.Set("X", b.X); settings.Set("Y", b.Y); settings.Set("Width", b.Width); settings.Set("Height", b.Height);
        settings.Set("Maximized", WindowState == FormWindowState.Maximized);
        settings.Set("Theme", Theme.Choice.ToString());
        settings.Save();
    }

    // ---------- Adding photos ----------

    void PickFolder()
    {
        // The Windows folder picker. Ctrl or Shift selects several folders at once.
        var chosen = FolderPicker.Show(this, "Choose folders with photos or videos", lastFolder);
        if (chosen.Length > 0) AddPaths(chosen);
    }

    void PickFiles()
    {
        using (var d = new OpenFileDialog { Multiselect = true, Filter = Exif.Filter, Title = "Choose photos or videos" })
        {
            if (lastFolder != null && Directory.Exists(lastFolder)) d.InitialDirectory = lastFolder;
            if (d.ShowDialog(this) == DialogResult.OK) AddPaths(d.FileNames);
        }
    }

    static bool HasFiles(DragEventArgs e) { return e.Data.GetDataPresent(DataFormats.FileDrop); }
    bool CanDrop(DragEventArgs e) { return !busy && HasFiles(e); }

    void OnDrop(object sender, DragEventArgs e)
    {
        ShowDropTarget(false);
        if (CanDrop(e)) AddPaths((string[])e.Data.GetData(DataFormats.FileDrop));
    }

    void ShowDropTarget(bool on)
    {
        if (dragging == on) return;
        dragging = on;
        border.BackColor = on ? Theme.Current.Link : Theme.Current.Border;
        UpdateEmpty();
    }

    // Reads the photos in the background so the window stays responsive, with a progress bar in the footer.
    // onlySubfolders: used when "Include subfolders" is turned on, to add just what is inside the subfolders
    // of folders already in the list. It shows no message when nothing is found.
    async void AddPaths(string[] paths, bool onlySubfolders = false)
    {
        if (busy || paths == null || paths.Length == 0) return;
        if (!onlySubfolders)
        {
            var first = paths[0];
            lastFolder = Directory.Exists(first) ? first : Path.GetDirectoryName(first);
            foreach (var p in paths)
            {
                if (Directory.Exists(p)) addedFolders.Add(Path.GetFullPath(p).TrimEnd('\\'));
                else if (File.Exists(p)) addedFiles.Add(Path.GetFullPath(p));
            }
        }
        SetBusy(true);
        bool subfolders = chkSub.Checked;
        var known = new HashSet<string>(seen, StringComparer.OrdinalIgnoreCase);
        IProgress<int[]> report = new Progress<int[]>(p =>
        {
            progress.Maximum = Math.Max(1, p[1]);
            progress.Value = Math.Min(p[0], progress.Maximum);
            Taskbar.Progress(this, p[0], p[1]);
            status.Text = "Reading " + p[0] + " of " + p[1] + "...";
        });
        int found = 0;
        List<Photo> read = await Task.Run(() =>
        {
            var files = new List<string>();
            foreach (var p in paths)
            {
                try
                {
                    if (Directory.Exists(p))
                    {
                        var root = Path.GetFullPath(p).TrimEnd('\\');
                        foreach (var f in FilesIn(root, subfolders))
                            if (!onlySubfolders || !string.Equals(Path.GetDirectoryName(f).TrimEnd('\\'), root, StringComparison.OrdinalIgnoreCase))
                                files.Add(f);
                    }
                    else if (File.Exists(p)) files.Add(p);
                }
                catch { }
            }
            var photoFiles = files.Where(Exif.IsPhoto).Select(f => Path.GetFullPath(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            found = photoFiles.Count;
            var todo = photoFiles.Where(f => !known.Contains(f)).ToList();
            var result = new List<Photo>();
            var lastReport = DateTime.MinValue;
            for (int i = 0; i < todo.Count; i++)
            {
                string src;
                var ph = new Photo { File = new FileInfo(todo[i]) };
                ph.Taken = Exif.Taken(todo[i], out src, out ph.Duration, out ph.TakenThere);
                if (ph.TakenThere.HasValue) src += " (" + Zone.Describe(ph.TakenThere.Value) + ")";
                ph.Source = src;
                ph.Status = ph.StatusNow;
                ph.Ticked = ph.Fixable;
                result.Add(ph);
                if (i == todo.Count - 1 || (DateTime.Now - lastReport).TotalMilliseconds > 50)
                {
                    report.Report(new[] { i + 1, todo.Count });
                    lastReport = DateTime.Now;
                }
            }
            return result;
        });
        foreach (var ph in read)
            if (seen.Add(ph.File.FullName)) photos.Add(ph);
        SetBusy(false);
        Fill();
        if (found == 0 && !onlySubfolders)
            Dialogs.Info(this, "No photos or videos found", "There are no photo or video files in what you added.");
    }

    // Lists the files in a folder, and in its subfolders if asked. A subfolder that can't be opened
    // (no access, or a system folder) is skipped, so the rest of the folder is still read.
    // Folder links (junctions) are not followed, so a link back to a parent can't loop forever.
    static List<string> FilesIn(string root, bool subfolders)
    {
        var files = new List<string>();
        var todo = new Stack<string>();
        todo.Push(root);
        while (todo.Count > 0)
        {
            var dir = todo.Pop();
            try { files.AddRange(Directory.GetFiles(dir)); } catch { }
            if (!subfolders) continue;
            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    try { if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
                    todo.Push(sub);
                }
            }
            catch { }
        }
        return files;
    }

    // Turning "Include subfolders" on adds the photos in the subfolders of folders already in the list;
    // turning it off takes them out again. Files added one by one always stay.
    void ApplySubfolderOption()
    {
        if (busy || addedFolders.Count == 0) return;
        if (chkSub.Checked) { AddPaths(addedFolders.ToArray(), true); return; }
        int before = photos.Count;
        photos.RemoveAll(ph =>
        {
            bool keep = addedFiles.Contains(ph.File.FullName) || addedFolders.Contains(ph.File.DirectoryName.TrimEnd('\\'));
            if (!keep) seen.Remove(ph.File.FullName);
            return !keep;
        });
        if (photos.Count != before) Fill();
    }

    // The name shown on a folder's group header: its path inside the folder the user added
    // (e.g. "100APPLE" or "DCIM\100APPLE"), so two subfolders with the same name are told apart.
    string FolderLabel(string dir)
    {
        var d = dir.TrimEnd('\\');
        var root = addedFolders.Where(r => d.Equals(r, StringComparison.OrdinalIgnoreCase)
                                        || d.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
                               .OrderByDescending(r => r.Length).FirstOrDefault();
        if (root == null) return d;                                    // a file added on its own: show its full folder
        string name = Path.GetFileName(root);
        if (string.IsNullOrEmpty(name)) name = root;                   // a whole drive, e.g. "E:"
        return d.Length == root.Length ? name : name + "\\" + d.Substring(root.Length + 1);
    }

    void SetBusy(bool on)
    {
        busy = on;
        progress.Value = 0;
        progress.Visible = on;
        if (!on) Taskbar.Clear(this);
        foreach (Control c in new Control[] { btnAddFolder, btnAddPhotos, btnClear, btnUndo, chkSub }) c.Enabled = !on;
        UseWaitCursor = on;
        if (on) { btnApply.Enabled = false; status.Text = "Reading files..."; }
        LayoutFooter();
    }

    // ---------- List ----------

    static int Compare<T>(T a, T b) where T : IComparable<T> { return a.CompareTo(b); }

    int ComparePhotos(Photo a, Photo b)
    {
        int c;
        switch (sortCol)
        {
            case ColName: c = string.Compare(a.File.Name, b.File.Name, StringComparison.CurrentCultureIgnoreCase); break;
            case ColModified: c = Compare(a.File.LastWriteTime, b.File.LastWriteTime); break;
            case ColTaken: c = Compare(a.Taken ?? DateTime.MaxValue, b.Taken ?? DateTime.MaxValue); break;
            case ColOff: c = Compare(a.Off ?? TimeSpan.MinValue, b.Off ?? TimeSpan.MinValue); break;
            case ColSource: c = string.Compare(a.Source, b.Source, StringComparison.CurrentCultureIgnoreCase); break;
            case ColStatus: c = string.Compare(a.Status, b.Status, StringComparison.CurrentCultureIgnoreCase); break;
            default: c = 0; break;
        }
        if (c == 0) c = string.Compare(a.File.FullName, b.File.FullName, StringComparison.CurrentCultureIgnoreCase);
        return sortAsc ? c : -c;
    }

    static string OffText(Photo ph)
    {
        if (!ph.Taken.HasValue) return "-";
        if (ph.Correct) return "";
        var d = ph.Off.Value;
        if (d.TotalDays >= 730) return Plural((int)(d.TotalDays / 365), "year");
        if (d.TotalDays >= 60) return Plural((int)(d.TotalDays / 30), "month");
        if (d.TotalDays >= 1) return Plural((int)d.TotalDays, "day");
        if (d.TotalHours >= 1) return Plural((int)d.TotalHours, "hour");
        if (d.TotalMinutes >= 1) return Plural((int)d.TotalMinutes, "minute");
        return Plural((int)d.TotalSeconds, "second");
    }
    const string Sep = "  |  ";
    static string Plural(int n, string word) { return n + " " + word + (n == 1 ? "" : "s"); }

    void Fill()
    {
        filling = true;
        // Remember which folders were closed, so refreshing the list keeps them closed.
        foreach (ListViewGroup g in list.Groups)
            if (Native.IsGroupCollapsed(list, g)) closedFolders.Add(g.Name); else closedFolders.Remove(g.Name);
        list.BeginUpdate();
        list.Items.Clear();
        list.Groups.Clear();
        var shown = photos.Where(ph => cboShow.SelectedIndex == 1 || !ph.Correct || ph.Status == "Fixed").ToList();
        if (sortCol >= 0) shown.Sort(ComparePhotos);

        // Files from two or more folders are grouped under a header per folder, like File Explorer's "Group by Folder".
        // Items keep the sort order inside each group; the groups themselves are in folder-name order.
        var byFolder = shown.GroupBy(ph => ph.File.DirectoryName, StringComparer.OrdinalIgnoreCase).ToList();
        bool grouped = byFolder.Count > 1;
        var groupOf = new Dictionary<string, ListViewGroup>(StringComparer.OrdinalIgnoreCase);
        if (grouped)
            foreach (var f in byFolder.OrderBy(f => FolderLabel(f.Key), StringComparer.CurrentCultureIgnoreCase))
            {
                var g = new ListViewGroup(f.Key, FolderLabel(f.Key)) { Tag = f.Count() };
                list.Groups.Add(g);
                groupOf[f.Key] = g;
            }
        // Group view must be on before the rows go in, or rows that belong to a group are not shown at all.
        list.ShowGroups = grouped;
        foreach (var ph in shown)
        {
            string tip = ph.File.FullName;
            if (ph.TakenThere.HasValue)
                tip += "\r\nTaken at " + ph.TakenThere.Value.ToString("dd MMM yyyy HH:mm") + " " + Zone.Describe(ph.TakenThere.Value)
                     + ", which is " + ph.Taken.Value.ToString("dd MMM yyyy HH:mm") + " on this PC.";
            if (ph.SavedDateOnly)
                tip += "\r\nThis file doesn't say when it was taken, only when it was last saved. It may be an edited copy."
                     + "\r\nIf you know when it was taken, right-click it and choose \"Set date...\".";
            else if (ph.Manual)
                tip += "\r\nDate chosen by you. Right-click and choose \"Reset to the file's own date\" to undo.";
            var row = new ListViewItem(ph.File.Name) { Tag = ph, ToolTipText = tip };
            row.SubItems.Add(ph.File.LastWriteTime.ToString(Fmt));
            row.SubItems.Add(ph.Taken.HasValue ? ph.Taken.Value.ToString(Fmt) : "-");
            row.SubItems.Add(OffText(ph));
            row.SubItems.Add(ph.Taken.HasValue ? ph.Source : "-");
            row.SubItems.Add(ph.Status);
            if (ph.Status == "Fixed") row.ForeColor = Theme.Current.Good;
            else if (ph.Status.StartsWith("Error")) row.ForeColor = Theme.Current.Bad;
            else if (!ph.Fixable) row.ForeColor = Theme.Current.Faded;
            row.Checked = ph.Ticked && ph.Fixable;
            if (grouped) row.Group = groupOf[ph.File.DirectoryName];
            list.Items.Add(row);
        }
        list.EndUpdate();
        foreach (ListViewGroup g in list.Groups) Native.SetGroupCollapsed(list, g, closedFolders.Contains(g.Name));
        filling = false;
        btnClear.Enabled = !busy && photos.Count > 0;
        Native.SetSortArrow(list, sortCol, sortAsc);
        UpdateEmpty();
        UpdateStatus();
    }

    void UpdateEmpty()
    {
        Action linkAction = null;
        if (dragging)
        {
            emptyText.Text = "Drop to add";
            emptyLink.Text = "";
        }
        else if (photos.Count == 0)
        {
            emptyText.Text = "Drag folders, photos or videos here";
            emptyLink.Text = "or choose a folder...";
            linkAction = PickFolder;
        }
        else if (list.Items.Count == 0)
        {
            emptyText.Text = "All " + photos.Count + " files already have the right date.";
            emptyLink.Text = "Show all files";
            linkAction = () => cboShow.SelectedIndex = 1;
        }
        emptyPanel.Visible = dragging || photos.Count == 0 || list.Items.Count == 0;
        emptyPanel.BackColor = dragging ? Theme.Current.DropBack : Theme.Current.ListBack;
        emptyText.ForeColor = dragging ? Theme.Current.Link : Theme.Current.Faded;
        emptyLink.Visible = linkAction != null;
        emptyLink.Tag = linkAction;
        emptyLink.LinkClicked -= OnEmptyLink;
        emptyLink.LinkClicked += OnEmptyLink;
        LayoutEmpty();
    }

    void OnEmptyLink(object sender, LinkLabelLinkClickedEventArgs e)
    {
        var a = emptyLink.Tag as Action;
        if (a != null) a();
    }

    void LayoutEmpty()
    {
        int w = emptyPanel.ClientSize.Width, h = emptyPanel.ClientSize.Height;
        emptyText.Bounds = new Rectangle(0, h / 2 - Dpi.S(40), w, Dpi.S(40));
        emptyLink.Location = new Point((w - emptyLink.PreferredWidth) / 2, h / 2 + Dpi.S(6));
    }

    void OnItemChecked(object sender, ItemCheckedEventArgs e)
    {
        if (filling) return;
        var ph = e.Item.Tag as Photo;
        if (ph == null) return;
        if (!ph.Fixable && e.Item.Checked) { e.Item.Checked = false; return; }
        ph.Ticked = e.Item.Checked;
        UpdateStatus();
    }

    void OnListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Delete) { RemoveSelected(); e.Handled = e.SuppressKeyPress = true; }
        else if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = e.SuppressKeyPress = true; }
        else if (e.Control && e.KeyCode == Keys.A)
        {
            list.BeginUpdate();
            foreach (ListViewItem r in list.Items) r.Selected = true;
            list.EndUpdate();
            e.Handled = e.SuppressKeyPress = true;
        }
    }

    Photo SelectedPhoto { get { return list.SelectedItems.Count == 1 ? (Photo)list.SelectedItems[0].Tag : null; } }

    void OpenSelected()
    {
        var ph = SelectedPhoto;
        if (ph == null) return;
        try { Process.Start(new ProcessStartInfo(ph.File.FullName) { UseShellExecute = true }); }
        catch (Exception ex) { Dialogs.Warning(this, "Couldn't open " + ph.File.Name, ex.Message); }
    }

    void ShowInExplorer()
    {
        var ph = SelectedPhoto;
        if (ph == null) return;
        try { Process.Start("explorer.exe", "/select,\"" + ph.File.FullName + "\""); } catch { }
    }

    // Removes photos from the list only. Files on disk are not touched.
    void RemoveSelected()
    {
        if (busy || list.SelectedItems.Count == 0) return;
        int index = list.SelectedIndices[0];
        foreach (ListViewItem r in list.SelectedItems)
        {
            var ph = (Photo)r.Tag;
            photos.Remove(ph); seen.Remove(ph.File.FullName);
        }
        Fill();
        if (list.Items.Count > 0)
        {
            var next = list.Items[Math.Min(index, list.Items.Count - 1)];
            next.Selected = true; next.Focused = true; next.EnsureVisible();
        }
    }

    void SetAll(bool on)
    {
        filling = true;
        list.BeginUpdate();
        foreach (ListViewItem r in list.Items)
        {
            var ph = (Photo)r.Tag;
            ph.Ticked = on && ph.Fixable;
            r.Checked = ph.Ticked;
        }
        list.EndUpdate();
        filling = false;
        UpdateStatus();
    }

    int TickedCount { get { return photos.Count(p => p.Ticked && p.Fixable); } }

    void UpdateStatus()
    {
        int tickable = list.Items.Cast<ListViewItem>().Count(r => ((Photo)r.Tag).Fixable);
        int tickedInList = list.CheckedItems.Count;
        chkAll.Enabled = tickable > 0;
        chkAll.CheckState = tickedInList == 0 ? CheckState.Unchecked
                          : tickedInList >= tickable ? CheckState.Checked
                          : CheckState.Indeterminate;
        if (busy) return;

        int ticked = TickedCount;
        bool folders = chkFolders.Checked && photos.Any(p => p.Taken.HasValue);
        // The button says exactly what will happen.
        btnApply.Text = ticked > 0 ? "Apply to " + ticked.ToString("N0") + (ticked == 1 ? " file" : " files")
                      : folders ? "Apply folder dates" : "Apply dates";
        btnApply.Enabled = ticked > 0 || folders;

        statusGood = false;
        status.ForeColor = Theme.Current.SubText;
        if (photos.Count == 0) status.Text = "Nothing added yet.";
        else
        {
            int wrong = photos.Count(p => p.Fixable);
            // Short facts with a thin divider between them, like the File Explorer status bar.
            status.Text = Plural(photos.Count, "file") + Sep + wrong.ToString("N0") + " with wrong date";
        }
        LayoutFooter();
    }

    void ShowResult(string text)
    {
        status.Text = text;
        statusGood = true;
        status.ForeColor = Theme.Current.Good;
        LayoutFooter();
    }

    void ShowUndo(List<Change> changes)
    {
        lastChanges = changes != null && changes.Count > 0 ? changes : null;
        btnUndo.Visible = lastChanges != null;
        LayoutFooter();
    }

    void LayoutFooter()
    {
        if (footer == null) return;
        int w = footer.ClientSize.Width;
        btnApply.Location = new Point(w - Dpi.S(12) - btnApply.Width, Dpi.S(14));
        chkFolders.Location = new Point(btnApply.Left - Dpi.S(18) - chkFolders.Width, Dpi.S(21));
        chkCreated.Location = new Point(chkFolders.Left - Dpi.S(16) - chkCreated.Width, Dpi.S(21));
        int x = Dpi.S(16), right = chkCreated.Left - Dpi.S(16);
        if (progress.Visible) { progress.Bounds = new Rectangle(x, Dpi.S(25), Dpi.S(150), Dpi.S(12)); x += Dpi.S(162); }
        if (btnUndo.Visible) right -= btnUndo.Width + Dpi.S(8);
        // The status text is only as wide as it needs to be, so Undo sits right after it.
        int textW = Math.Min(Math.Max(0, right - x), TextRenderer.MeasureText(status.Text, status.Font).Width + Dpi.S(8));
        status.Bounds = new Rectangle(x, Dpi.S(20), textW, Dpi.S(22));
        if (btnUndo.Visible) btnUndo.Location = new Point(x + textW + Dpi.S(4), Dpi.S(14));
    }

    // ---------- Applying and undoing ----------

    void Apply()
    {
        if (busy) return;
        int ok = 0, fail = 0;
        var changes = new List<Change>();
        foreach (var ph in photos.Where(p => p.Ticked && p.Fixable).ToList())
        {
            try
            {
                var t = ph.Taken.Value;
                var before = new Change { Path = ph.File.FullName, Created = ph.File.CreationTime, Modified = ph.File.LastWriteTime, Photo = ph };
                if (chkCreated.Checked) ph.File.CreationTime = t;
                ph.File.LastWriteTime = t;
                ph.File.Refresh();
                changes.Add(before);
                ph.Status = "Fixed"; ph.Ticked = false; ok++;
            }
            catch (Exception ex) { ph.Status = "Error: " + ex.Message; fail++; }
        }

        // Each folder that holds listed photos gets the newest date taken among them.
        // Changing a file's dates doesn't touch its folder's dates, so the order here doesn't matter.
        int foldersOk = 0; var folderErrors = new List<string>();
        if (chkFolders.Checked)
        {
            foreach (var g in photos.Where(p => p.Taken.HasValue).GroupBy(p => p.File.DirectoryName, StringComparer.OrdinalIgnoreCase))
            {
                var t = g.Max(p => p.BestDate);
                try
                {
                    var dir = new DirectoryInfo(g.Key);
                    bool same = Math.Abs((dir.LastWriteTime - t).TotalSeconds) <= 2
                                && (!chkCreated.Checked || Math.Abs((dir.CreationTime - t).TotalSeconds) <= 2);
                    if (same) continue;
                    var before = new Change { Path = dir.FullName, IsFolder = true, Created = dir.CreationTime, Modified = dir.LastWriteTime };
                    if (chkCreated.Checked) dir.CreationTime = t;
                    dir.LastWriteTime = t;
                    changes.Add(before);
                    foldersOk++;
                }
                catch (Exception ex) { folderErrors.Add(Path.GetFileName(g.Key) + ": " + ex.Message); }
            }
        }

        Fill();
        ShowUndo(changes);
        var parts = new List<string>();
        if (ok > 0 || !chkFolders.Checked) parts.Add(Plural(ok, "file") + " fixed");
        if (chkFolders.Checked) parts.Add(Plural(foldersOk, "folder date") + " changed");
        ShowResult(string.Join(Sep, parts));

        // Success is shown in the footer; only problems need a message box.
        if (fail > 0 || folderErrors.Count > 0)
        {
            string msg = "";
            if (fail > 0) msg += Plural(fail, "file") + " could not be changed. The Status column says why.";
            if (folderErrors.Count > 0) msg += (msg == "" ? "" : "\r\n\r\n") + "These folders could not be changed:\r\n" + string.Join("\r\n", folderErrors);
            Dialogs.Warning(this, "Some dates could not be changed", msg);
        }
    }

    void Undo()
    {
        if (busy || lastChanges == null) return;
        int photosBack = 0, foldersBack = 0; var errors = new List<string>();
        foreach (var c in lastChanges)
        {
            try
            {
                if (c.IsFolder) { Directory.SetCreationTime(c.Path, c.Created); Directory.SetLastWriteTime(c.Path, c.Modified); }
                else { File.SetCreationTime(c.Path, c.Created); File.SetLastWriteTime(c.Path, c.Modified); }
                if (c.Photo != null)
                {
                    c.Photo.File.Refresh();
                    c.Photo.Status = c.Photo.StatusNow;
                    c.Photo.Ticked = c.Photo.Fixable;
                }
                if (c.IsFolder) foldersBack++; else photosBack++;
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(c.Path) + ": " + ex.Message); }
        }
        ShowUndo(null);
        Fill();
        var back = new List<string>();
        if (photosBack > 0) back.Add(Plural(photosBack, "file"));
        if (foldersBack > 0) back.Add(Plural(foldersBack, "folder"));
        ShowResult(back.Count > 0 ? string.Join(" and ", back) + " back to the old date" : "Nothing to undo");
        if (errors.Count > 0)
            Dialogs.Warning(this, "Some dates could not be put back", string.Join("\r\n", errors));
    }

    // The app tells Windows it scales itself (so text is sharp above 100%) in src\app.manifest.
    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm(args));
    }
}
