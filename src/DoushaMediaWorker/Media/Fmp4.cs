using System.Buffers.Binary;

namespace DoushaMediaWorker.Media;

/// <summary>A sample of a fragment: decode time and duration in the track timescale, size in bytes.</summary>
public readonly record struct Fmp4Sample(long DecodeTime, uint Duration, uint Size);

/// <summary>What the init segment says about timing.</summary>
public sealed record Fmp4Init(uint Timescale, uint DefaultSampleDuration, uint DefaultSampleSize);

/// <summary>Minimal ISO-BMFF reader for the timing of fMP4 segments, and the moof sequence patch of the merger.</summary>
public static class Fmp4
{
    public readonly record struct Box(string Type, int Start, int HeaderSize, int Size)
    {
        public int Body => Start + HeaderSize;
        public int End => Start + Size;
    }

    public static IEnumerable<Box> Boxes(byte[] data, int start, int end)
    {
        var p = start;
        while (p + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
            var type = System.Text.Encoding.ASCII.GetString(data, p + 4, 4);
            var header = 8;
            if (size == 1)
            {
                if (p + 16 > end) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(p + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }

            if (size < header || p + size > end) throw new InvalidDataException($"截断的 MP4 box '{type}' 位于 {p}");
            yield return new Box(type, p, header, (int)size);
            p += (int)size;
        }
    }

    static Box? Find(byte[] data, Box parent, string type) =>
        Boxes(data, parent.Body, parent.End).Cast<Box?>().FirstOrDefault(b => b!.Value.Type == type);

    /// <summary>Timescale (first trak's mdhd) and trex defaults.</summary>
    public static Fmp4Init ReadInit(byte[] data)
    {
        var moov = Boxes(data, 0, data.Length).FirstOrDefault(b => b.Type == "moov");
        if (moov.Type is null) throw new InvalidDataException("init 段没有 moov");
        uint timescale = 0, dur = 0, size = 0;
        if (Find(data, moov, "trak") is { } trak && Find(data, trak, "mdia") is { } mdia && Find(data, mdia, "mdhd") is { } mdhd)
        {
            var version = data[mdhd.Body];
            var at = mdhd.Body + 4 + (version == 1 ? 16 : 8);
            timescale = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        }

        if (Find(data, moov, "mvex") is { } mvex && Find(data, mvex, "trex") is { } trex)
        {
            // version/flags, track_ID, default_sample_description_index, default_sample_duration, default_sample_size
            dur = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(trex.Body + 12));
            size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(trex.Body + 16));
        }

        if (timescale == 0) throw new InvalidDataException("init 段没有 timescale");
        return new Fmp4Init(timescale, dur, size);
    }

    /// <summary>
    /// Every sample of every fragment of a media segment. With retimeFrom, each tfdt is rewritten so the fragments follow
    /// on from that decode time without gap (segments of a resumed run start from zero); the returned times are the new ones.
    /// </summary>
    public static List<Fmp4Sample> ReadSamples(byte[] data, Fmp4Init init, long? retimeFrom = null)
    {
        var samples = new List<Fmp4Sample>();
        var next = retimeFrom ?? 0;
        foreach (var moof in Boxes(data, 0, data.Length).Where(b => b.Type == "moof"))
        {
            foreach (var traf in Boxes(data, moof.Body, moof.End).Where(b => b.Type == "traf"))
            {
                uint defDur = init.DefaultSampleDuration, defSize = init.DefaultSampleSize;
                long time = next;
                foreach (var box in Boxes(data, traf.Body, traf.End))
                {
                    var b = box.Body;
                    switch (box.Type)
                    {
                        case "tfhd":
                        {
                            var flags = ReadFlags(data, b);
                            var p = b + 8; // version/flags + track_ID
                            if ((flags & 0x01) != 0) p += 8;
                            if ((flags & 0x02) != 0) p += 4;
                            if ((flags & 0x08) != 0) { defDur = U32(data, p); p += 4; }
                            if ((flags & 0x10) != 0) defSize = U32(data, p);
                            break;
                        }
                        case "tfdt":
                            if (retimeFrom is null)
                            {
                                time = data[b] == 1 ? (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(b + 4)) : U32(data, b + 4);
                            }
                            else
                            {
                                time = next;
                                if (data[b] == 1) BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(b + 4), (ulong)next);
                                else BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(b + 4), (uint)next);
                            }

                            break;
                        case "trun":
                        {
                            var flags = ReadFlags(data, b);
                            var count = U32(data, b + 4);
                            var p = b + 8;
                            if ((flags & 0x01) != 0) p += 4;
                            if ((flags & 0x04) != 0) p += 4;
                            for (var i = 0; i < count; i++)
                            {
                                var d = defDur;
                                var s = defSize;
                                if ((flags & 0x100) != 0) { d = U32(data, p); p += 4; }
                                if ((flags & 0x200) != 0) { s = U32(data, p); p += 4; }
                                if ((flags & 0x400) != 0) p += 4;
                                if ((flags & 0x800) != 0) p += 4;
                                samples.Add(new Fmp4Sample(time, d, s));
                                time += d;
                            }

                            break;
                        }
                    }
                }

                next = time;
            }
        }

        return samples;
    }

    /// <summary>Renumbers the mfhd sequence numbers from next on (segments from separate runs restart at 1).</summary>
    public static int RenumberFragments(byte[] data, int next)
    {
        foreach (var moof in Boxes(data, 0, data.Length).Where(b => b.Type == "moof"))
        {
            foreach (var mfhd in Boxes(data, moof.Body, moof.End).Where(b => b.Type == "mfhd"))
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(mfhd.Body + 4), (uint)next);
            next++;
        }

        return next;
    }

    static uint ReadFlags(byte[] data, int at) => U32(data, at) & 0xFFFFFF;

    static uint U32(byte[] data, int at) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
}
