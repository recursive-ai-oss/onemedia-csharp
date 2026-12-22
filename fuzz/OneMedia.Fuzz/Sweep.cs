using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RecursiveAI.OneMedia.Fuzz;

/// <summary>
/// A deterministic sweep over real files for the <c>open-mp4</c> and <c>open-mkv</c> targets: every file is cut at every box or element
/// boundary and at random points, and its size, offset, count and time fields are given extreme values, one and several at a time.
/// Ancestors are re-sized around a changed child, so the reader gets past the outer structure.
/// <code>fuzz sweep &lt;out-dir&gt; &lt;file or directory&gt;...</code>
/// Findings are saved in the input format of the targets, one per distinct exception site. The files are swept side by side, so a run stopped
/// by <c>ONEMEDIA_SWEEP_SECONDS</c> has covered each of them equally.
/// </summary>
internal static class Sweep
{
    private sealed class Node
    {
        public byte[] Head = [];       // MP4: the four-character type; EBML: the element ID.
        public byte[] Data = [];       // A leaf's payload, or what precedes the children of a container.
        public List<Node>? Children;
        public byte[]? Size;           // A forced size field, or null to compute it.
        public bool Large;             // MP4: written with a 64-bit size.
    }

    private static readonly string[] Mp4Containers = ["moov", "trak", "mdia", "minf", "stbl", "mvex", "moof", "traf", "edts", "udta", "ilst", "dinf", "mfra", "tref"];

    private static readonly uint[] EbmlMasters =
    [
        0x1A45DFA3, 0x18538067, 0x114D9B74, 0x4DBB, 0x1549A966, 0x1654AE6B, 0xAE, 0xE0, 0xE1, 0x6D80, 0x6240, 0x5034, 0x5035, 0x1C53BB6B, 0xBB, 0xB7,
        0x1F43B675, 0xA0, 0x75A1, 0xA6, 0x1043A770, 0x45B9, 0xB6, 0x80, 0x1254C367, 0x7373, 0x63C0, 0x67C8, 0x1941A469, 0x61A7, 0x55B0, 0x55D0, 0x7670,
    ];

    public static int Run(string[] args)
    {
        string outDir = args[0];
        Directory.CreateDirectory(outDir);
        List<string> files = [];
        foreach (string a in args[1..])
        {
            files.AddRange(Directory.Exists(a) ? Directory.GetFiles(a) : [a]);
        }

        files.Sort(StringComparer.Ordinal);
        int threads = Environment.ProcessorCount;
        ConcurrentDictionary<string, int> findings = new();
        long runs = 0;
        var clock = Stopwatch.StartNew();
        double seconds = double.TryParse(Environment.GetEnvironmentVariable("ONEMEDIA_SWEEP_SECONDS"), System.Globalization.CultureInfo.InvariantCulture, out double limit) ? limit : double.MaxValue;
        long[] since = new long[threads + 64];
        using Timer watchdog = new(
            _ =>
            {
                for (int i = 0; i < since.Length; i++)
                {
                    long s = Volatile.Read(ref since[i]);
                    if (s != 0 && Stopwatch.GetElapsedTime(s).TotalSeconds > 60)
                    {
                        Console.WriteLine($"HANG: worker {i}; input in {Path.Combine(outDir, $"current-{i}.bin")}");
                        Environment.Exit(3);
                    }
                }
            },
            null,
            1000,
            1000);

        int slot = -1;
        ThreadLocal<int> worker = new(() => Interlocked.Increment(ref slot));
        Parallel.ForEach(
            Interleave(files).TakeWhile(_ => clock.Elapsed.TotalSeconds < seconds),
            new ParallelOptions { MaxDegreeOfParallelism = threads },
            m =>
            {
                int w = worker.Value % since.Length;
                byte[] input = new byte[m.File.Length + 2];
                input[0] = (byte)m.Way;
                input[1] = (byte)m.Flags;
                m.File.CopyTo(input, 2);
                File.WriteAllBytes(Path.Combine(outDir, $"current-{w}.bin"), input);
                Volatile.Write(ref since[w], Stopwatch.GetTimestamp());
                try
                {
                    OpenTarget.Run(m.Way, m.Flags, m.File);
                }
                catch (Exception e)
                {
                    string site = (e.StackTrace ?? "").Split('\n').FirstOrDefault(l => l.Contains("OneMedia", StringComparison.Ordinal) && !l.Contains(".Fuzz.", StringComparison.Ordinal))?.Trim() ?? "?";
                    int line = site.IndexOf(" in ", StringComparison.Ordinal);
                    string key = e.GetType().Name + " @ " + (line > 0 ? site[..line] + site[site.LastIndexOf('/')..] : site);
                    int n = findings.AddOrUpdate(key, 1, (_, c) => c + 1);
                    if (n == 1)
                    {
                        string name = $"finding-{findings.Count:D3}-{m.Name}";
                        File.WriteAllBytes(Path.Combine(outDir, name + ".bin"), input);
                        File.WriteAllText(Path.Combine(outDir, name + ".txt"), $"way {m.Way} flags {m.Flags}\n{e}\n");
                        Console.WriteLine($"FINDING {name}: {key}: {e.Message.Split('\n')[0]}");
                    }
                }

                Volatile.Write(ref since[w], 0);
                long done = Interlocked.Increment(ref runs);
                if (done % 100_000 == 0)
                {
                    Console.WriteLine($"{done} runs, {findings.Count} distinct findings, {clock.Elapsed.TotalSeconds:F0} s");
                }
            });

        foreach (var (key, count) in findings.OrderByDescending(k => k.Value))
        {
            Console.WriteLine($"{count,8}  {key}");
        }

        Console.WriteLine($"swept {files.Count} files: {runs} runs, {findings.Count} distinct findings, {clock.Elapsed.TotalSeconds:F0} s");
        return findings.IsEmpty ? 0 : 1;
    }

    /// <summary>
    /// Work that grows faster than the file: every kind of box or element repeated until the file is large, with the time and memory each
    /// such file costs printed when they are out of proportion.
    /// <code>fuzz repeat &lt;out-dir&gt; &lt;file or directory&gt;...</code>
    /// </summary>
    public static int Repeat(string[] args)
    {
        Directory.CreateDirectory(args[0]);
        HashSet<string> seen = [];
        int slow = 0, runs = 0;
        foreach (string path in args[1..].SelectMany(a => Directory.Exists(a) ? Directory.GetFiles(a) : [a]).Order(StringComparer.Ordinal))
        {
            byte[] original = File.ReadAllBytes(path);
            if (original.Length is < 16 or > 1 << 19)
            {
                continue;
            }

            bool mkv = original[0] == 0x1A && original[1] == 0x45;
            List<Node> roots = mkv ? ParseEbml(original, 0, original.Length, 0) : ParseMp4(original, 0, original.Length, 0);
            List<Node> parents = [new Node { Children = roots }];
            Collect(roots, parents);
            foreach (Node parent in parents.Where(n => n.Children is not null))
            {
                List<Node> children = parent.Children!;
                for (int c = 0; c < children.Count; c++)
                {
                    Node child = children[c];
                    string kind = $"{(mkv ? "mkv" : "mp4")}:{Convert.ToHexString(parent.Head)}/{Convert.ToHexString(child.Head)}";
                    int size = Write([child], mkv).Length;
                    if (child.Head.Length == 0 || size == 0 || size > 100_000 || !seen.Add(kind))
                    {
                        continue;
                    }

                    foreach (int target in (int[])[256 << 10, 2 << 20])
                    {
                        children.InsertRange(c, Enumerable.Repeat(child, Math.Max(1, target / size)));
                        byte[] file = Write(roots, mkv);
                        children.RemoveRange(c, Math.Max(1, target / size));
                        foreach (int way in (int[])[3, 10])
                        {
                            runs++;
                            byte[] input = [(byte)way, 0, .. file];
                            File.WriteAllBytes(Path.Combine(args[0], "current.bin"), input);
                            long before = GC.GetAllocatedBytesForCurrentThread();
                            var clock = Stopwatch.StartNew();
                            string failure = "";
                            try
                            {
                                OpenTarget.Run(way, 0, file);
                            }
                            catch (Exception e)
                            {
                                failure = e.GetType().Name + ": " + e.Message.Split('\n')[0];
                            }

                            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                            if (failure.Length > 0 || clock.Elapsed.TotalSeconds > 3 || allocated > 512L << 20)
                            {
                                slow++;
                                Console.WriteLine($"{Path.GetFileName(path)} {kind} way {way}: {file.Length} bytes, {clock.Elapsed.TotalSeconds:F1} s, {allocated >> 20} MiB {failure}");
                                File.WriteAllBytes(Path.Combine(args[0], $"repeat-{slow:D3}.bin"), input);
                            }
                        }
                    }
                }
            }
        }

        Console.WriteLine($"repeated {seen.Count} kinds: {runs} runs, {slow} out of proportion");
        return slow == 0 ? 0 : 1;
    }

    private static IEnumerable<(string Name, int Way, int Flags, byte[] File)> Interleave(List<string> files)
    {
        List<IEnumerator<(string, int, int, byte[])>> open = files.Select(f => Mutants(f).GetEnumerator()).ToList();
        while (open.Count > 0)
        {
            for (int i = open.Count - 1; i >= 0; i--)
            {
                if (open[i].MoveNext())
                {
                    yield return open[i].Current;
                }
                else
                {
                    open[i].Dispose();
                    open.RemoveAt(i);
                }
            }
        }
    }

    private static IEnumerable<(string Name, int Way, int Flags, byte[] File)> Mutants(string path)
    {
        byte[] original = File.ReadAllBytes(path);
        if (original.Length is < 16 or > 1 << 19)
        {
            yield break;
        }

        bool mkv = original[0] == 0x1A && original[1] == 0x45;
        string name = Path.GetFileName(path);
        Random random = new(Seed(name));
        int i = 0;
        (string, int, int, byte[]) Make(byte[] file)
        {
            i++;
            return (name, i % OpenTarget.Ways, (i / OpenTarget.Ways) % 4, file);
        }

        for (int way = 0; way < OpenTarget.Ways; way++)
        {
            for (int flags = 0; flags < 4; flags++)
            {
                yield return (name, way, flags, original);
            }
        }

        List<Node> roots;
        try
        {
            roots = mkv ? ParseEbml(original, 0, original.Length, 0) : ParseMp4(original, 0, original.Length, 0);
        }
        catch (ArgumentException)
        {
            yield break;
        }

        // Cuts at, just after and just before every boundary, then anywhere.
        HashSet<int> cuts = [];
        foreach (int at in Boundaries(original, mkv))
        {
            foreach (int d in (int[])[-1, 0, 1, 2, 4, 8, 12, 16])
            {
                cuts.Add(Math.Clamp(at + d, 0, original.Length));
            }
        }

        for (int k = 0; k < 300; k++)
        {
            cuts.Add(random.Next(original.Length));
        }

        foreach (int cut in cuts.Order())
        {
            // Each cut through every way in: what is missing at the end matters most to the readers that cannot ask for a length.
            for (int way = 0; way < OpenTarget.Ways; way++)
            {
                yield return (name, way, cut % 4, original[..cut]);
            }
        }

        List<Node> all = [];
        Collect(roots, all);
        List<Node> targets = all.Where(n => n.Children is null && !IsMedia(n, mkv)).ToList();
        List<byte[]> extremes = Extremes(original.Length);

        // Size fields.
        foreach (Node n in all)
        {
            foreach (byte[] size in mkv ? EbmlSizes(original.Length) : Mp4Sizes(original.Length))
            {
                n.Size = size;
                n.Large = !mkv && size.Length == 8;
                yield return Make(Write(roots, mkv));
                n.Size = null;
                n.Large = false;
            }

            if (!mkv)
            {
                n.Large = true;
                yield return Make(Write(roots, mkv));
                n.Large = false;
            }
        }

        foreach (Node n in targets)
        {
            byte[] data = n.Data;
            if (mkv)
            {
                // The element's value replaced as a whole, at every width a reader takes.
                foreach (byte[] value in extremes)
                {
                    n.Data = value;
                    yield return Make(Write(roots, mkv));
                }

                foreach (int length in (int[])[0, 1, 9, 4096])
                {
                    n.Data = Enumerable.Repeat((byte)0xFF, length).ToArray();
                    yield return Make(Write(roots, mkv));
                }

                n.Data = data;
            }

            // A field written over each position: the head of the payload, then its tail.
            foreach (int at in Positions(data.Length))
            {
                foreach (byte[] value in extremes)
                {
                    if (at + value.Length > data.Length)
                    {
                        continue;
                    }

                    n.Data = (byte[])data.Clone();
                    value.CopyTo(n.Data, at);
                    yield return Make(Write(roots, mkv));
                }
            }

            // The payload shortened and lengthened inside a parent that stays consistent.
            for (int length = 0; length < Math.Min(data.Length, 40); length++)
            {
                n.Data = data[..length];
                yield return Make(Write(roots, mkv));
            }

            n.Data = data;
        }

        // A node dropped, doubled, or nested inside itself many times.
        foreach (Node parent in all.Where(n => n.Children is not null))
        {
            List<Node> children = parent.Children!;
            for (int c = 0; c < Math.Min(children.Count, 40); c++)
            {
                Node child = children[c];
                children.RemoveAt(c);
                yield return Make(Write(roots, mkv));
                children.Insert(c, child);
                children.Insert(c, child);
                yield return Make(Write(roots, mkv));
                children.RemoveAt(c);
            }

            Node nested = new() { Head = parent.Head, Data = parent.Data, Children = [.. children] };
            for (int depth = 0; depth < 2000; depth++)
            {
                if (depth is 30 or 80 or 1999)
                {
                    parent.Children = [nested];
                    yield return Make(Write(roots, mkv));
                    parent.Children = children;
                }

                nested = new Node { Head = parent.Head, Children = [nested] };
            }
        }

        // Several fields at once, and stray bytes.
        for (int k = 0; k < 20_000 && targets.Count > 0; k++)
        {
            List<(Node, byte[])> undo = [];
            for (int f = 2 + random.Next(4); f > 0; f--)
            {
                Node n = targets[random.Next(targets.Count)];
                if (n.Data.Length == 0)
                {
                    continue;
                }

                undo.Add((n, n.Data));
                n.Data = (byte[])n.Data.Clone();
                byte[] value = random.Next(3) == 0 ? [(byte)random.Next(256)] : extremes[random.Next(extremes.Count)];
                int at = random.Next(n.Data.Length);
                value.AsSpan(0, Math.Min(value.Length, n.Data.Length - at)).CopyTo(n.Data.AsSpan(at));
            }

            byte[] file = Write(roots, mkv);
            if (random.Next(4) == 0)
            {
                file = file[..random.Next(file.Length)];
            }

            yield return Make(file);
            for (int u = undo.Count - 1; u >= 0; u--)
            {
                undo[u].Item1.Data = undo[u].Item2;
            }
        }
    }

    private static int Seed(string name)
    {
        int h = 17;
        foreach (char c in name)
        {
            h = unchecked((h * 31) + c);
        }

        return h;
    }

    private static bool IsMedia(Node n, bool mkv) => mkv ? n.Data.Length > 2048 : Encoding.Latin1.GetString(n.Head) == "mdat";

    private static IEnumerable<int> Positions(int length)
    {
        for (int i = 0; i < Math.Min(length, 160); i++)
        {
            yield return i;
        }

        for (int i = Math.Max(160, length - 32); i < length; i++)
        {
            yield return i;
        }
    }

    private static List<byte[]> Extremes(int length)
    {
        List<byte[]> list = [];
        foreach (uint v in (uint[])[0, 1, 0x7FFF_FFFF, 0x8000_0000, 0xFFFF_FFF0, 0xFFFF_FFFF, (uint)length, 0x00FF_FFFF])
        {
            byte[] b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            list.Add(b);
        }

        foreach (ulong v in (ulong[])[0x7FFF_FFFF_FFFF_FFFF, 0x7FFF_FFFF_FFFF_FFFF - (ulong)length, 0x7FFF_FFFF_FFFF_FF00, 0x8000_0000_0000_0000, 0xFFFF_FFFF_FFFF_FFFF, 0xFFFF_FFFF_FFFF_FFF0, 0x0000_0001_0000_0000, 0x4000_0000_0000_0000])
        {
            byte[] b = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, v);
            list.Add(b);
        }

        // As floating-point fields: not a number, infinity, the largest and a negative duration.
        foreach (double v in (double[])[double.NaN, double.PositiveInfinity, double.MaxValue, -1e30])
        {
            byte[] b = new byte[8];
            BinaryPrimitives.WriteDoubleBigEndian(b, v);
            list.Add(b);
        }

        return list;
    }

    private static IEnumerable<byte[]> Mp4Sizes(int length)
    {
        foreach (uint v in (uint[])[0, 7, 8, 9, 12, 16, 0x7FFF_FFFF, 0xFFFF_FFFF, (uint)length])
        {
            byte[] b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            yield return b;
        }

        foreach (ulong v in (ulong[])[0, 15, 16, 0x7FFF_FFFF_FFFF_FFFF, 0x7FFF_FFFF_FFFF_FFF0, 0x8000_0000_0000_0000, 0xFFFF_FFFF_FFFF_FFFF, 0x1_0000_0000])
        {
            byte[] b = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, v);
            yield return b;
        }
    }

    private static IEnumerable<byte[]> EbmlSizes(int length)
    {
        yield return [0x80];
        yield return [0x81];
        yield return [0xFF];
        yield return [0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        foreach (ulong v in (ulong[])[0, (ulong)length, (ulong)length * 2, 0x7FFF_FFFF, 0xFFFF_FFFF, 0x00FF_FFFF_FFFF_FFFE, 0x0080_0000_0000_0000])
        {
            byte[] b = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, v);
            b[0] = 0x01;
            yield return b;
        }
    }

    private static void Collect(List<Node> nodes, List<Node> into)
    {
        foreach (Node n in nodes)
        {
            into.Add(n);
            if (n.Children is not null)
            {
                Collect(n.Children, into);
            }
        }
    }

    private static List<Node> ParseMp4(byte[] file, int start, int end, int depth)
    {
        List<Node> list = [];
        int p = start;
        while (p + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(p));
            int header = 8;
            if (size == 1 && p + 16 <= end)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(p + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = end - p;
            }

            if (size < header || size > end - p)
            {
                break;
            }

            Node n = new() { Head = file[(p + 4)..(p + 8)] };
            string type = Encoding.Latin1.GetString(n.Head);
            int body = p + header;
            int stop = p + (int)size;
            int lead = type == "stsd" ? 8 : type == "meta" && body + 8 <= stop && Encoding.Latin1.GetString(file, body + 4, 4) != "hdlr" ? 4 : 0;
            if (depth < 12 && (Mp4Containers.Contains(type) || type is "stsd" or "meta") && body + lead <= stop)
            {
                n.Data = file[body..(body + lead)];
                n.Children = ParseMp4(file, body + lead, stop, depth + 1);
            }
            else
            {
                n.Data = file[body..stop];
            }

            list.Add(n);
            p = stop;
        }

        if (p < end)
        {
            // Bytes that are not a box stay where they are.
            list.Add(new Node { Head = [], Data = file[p..end] });
        }

        return list;
    }

    private static int VintLength(byte first) => first == 0 ? 0 : System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;

    private static List<Node> ParseEbml(byte[] file, int start, int end, int depth)
    {
        List<Node> list = [];
        int p = start;
        while (p < end)
        {
            int idLength = VintLength(file[p]);
            if (idLength is 0 or > 4 || p + idLength >= end)
            {
                break;
            }

            uint id = 0;
            for (int i = 0; i < idLength; i++)
            {
                id = (id << 8) | file[p + i];
            }

            int sizeLength = VintLength(file[p + idLength]);
            if (sizeLength == 0 || p + idLength + sizeLength > end)
            {
                break;
            }

            long size = file[p + idLength] & (0xFF >> sizeLength);
            bool unknown = size == (0xFF >> sizeLength);
            for (int i = 1; i < sizeLength; i++)
            {
                size = (size << 8) | (uint)file[p + idLength + i];
                unknown &= file[p + idLength + i] == 0xFF;
            }

            int body = p + idLength + sizeLength;
            if (unknown)
            {
                size = end - body;
            }

            int stop = body + (int)Math.Min(size, end - body);
            Node n = new() { Head = file[p..(p + idLength)] };
            if (depth < 12 && EbmlMasters.Contains(id))
            {
                n.Children = ParseEbml(file, body, stop, depth + 1);
            }
            else
            {
                n.Data = file[body..stop];
            }

            list.Add(n);
            p = stop;
        }

        if (p < end)
        {
            list.Add(new Node { Head = [], Data = file[p..end] });
        }

        return list;
    }

    private static List<int> Boundaries(byte[] file, bool mkv)
    {
        List<int> found = [];
        Walk(mkv ? ParseEbml(file, 0, file.Length, 0) : ParseMp4(file, 0, file.Length, 0), 0);
        return found;

        int Walk(List<Node> nodes, int at)
        {
            foreach (Node n in nodes)
            {
                found.Add(at);
                int length = Write([n], mkv).Length;
                if (n.Children is not null)
                {
                    int inner = n.Children.Sum(c => Write([c], mkv).Length);
                    Walk(n.Children, at + length - inner);
                }

                at += length;
                found.Add(at);
            }

            return at;
        }
    }

    private static byte[] Write(List<Node> nodes, bool mkv)
    {
        MemoryStream output = new();
        foreach (Node n in nodes)
        {
            Write(n, mkv, output);
        }

        return output.ToArray();
    }

    private static void Write(Node n, bool mkv, MemoryStream output)
    {
        if (n.Head.Length == 0)
        {
            output.Write(n.Data);
            return;
        }

        byte[] body = n.Data;
        if (n.Children is not null)
        {
            MemoryStream inner = new();
            inner.Write(n.Data);
            foreach (Node c in n.Children)
            {
                Write(c, mkv, inner);
            }

            body = inner.ToArray();
        }

        Span<byte> word = stackalloc byte[8];
        if (mkv)
        {
            output.Write(n.Head);
            if (n.Size is not null)
            {
                output.Write(n.Size);
            }
            else
            {
                int width = 1;
                while (width < 8 && body.Length >= (1L << (7 * width)) - 1)
                {
                    width++;
                }

                BinaryPrimitives.WriteUInt64BigEndian(word, (ulong)(uint)body.Length | (1UL << (7 * width)));
                output.Write(word[(8 - width)..]);
            }
        }
        else if (n.Large)
        {
            BinaryPrimitives.WriteUInt32BigEndian(word, 1);
            output.Write(word[..4]);
            output.Write(n.Head);
            if (n.Size is not null)
            {
                output.Write(n.Size);
            }
            else
            {
                BinaryPrimitives.WriteUInt64BigEndian(word, (ulong)body.Length + 16);
                output.Write(word);
            }
        }
        else
        {
            if (n.Size is not null)
            {
                output.Write(n.Size);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(word, (uint)body.Length + 8);
                output.Write(word[..4]);
            }

            output.Write(n.Head);
        }

        output.Write(body);
    }
}
