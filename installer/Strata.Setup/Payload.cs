using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Strata.Setup;

/// <summary>
/// La app comprimida pegada al final del ejecutable (la arma scripts\build-installer.ps1):
/// [instalador][bloque 0]...[bloque N][índice UTF-8][largo del instalador: int64][largo del índice: int32]["STRATAPK"].
/// Cada bloque es LZMA "raw" con varios archivos seguidos; se descomprimen en paralelo.
/// El índice tiene una línea por dato, separada por tabuladores:
///   version  1.63.0
///   lzma     lc lp pb dict
///   block    largo-descomprimido largo-comprimido sha256-descomprimido
///   file     bloque largo ruta-relativa
/// </summary>
internal sealed class Payload
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("STRATAPK");

    public sealed record Block(long Offset, long RawLength, long Length, string Sha256);
    public sealed record Entry(int Block, long Length, string Path);

    public string Path { get; private set; } = "";
    public long StubLength { get; private set; }
    public string Version { get; private set; } = "";
    public int Lc { get; private set; }
    public int Lp { get; private set; }
    public int Pb { get; private set; }
    public int Dict { get; private set; }
    public List<Block> Blocks { get; } = new();
    public List<Entry> Files { get; } = new();
    public long TotalLength => Blocks.Sum(b => b.RawLength);

    /// <summary>Lee el índice del ejecutable; null si no trae la app (es el desinstalador).</summary>
    public static Payload TryOpen(string exe)
    {
        using var fs = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 20) return null;
        var tail = new byte[20];
        fs.Seek(-20, SeekOrigin.End);
        ReadExact(fs, tail, 20);
        if (!tail.Skip(12).SequenceEqual(Magic)) return null;
        long stub = BitConverter.ToInt64(tail, 0);
        int indexLength = BitConverter.ToInt32(tail, 8);
        var index = new byte[indexLength];
        fs.Seek(-20 - indexLength, SeekOrigin.End);
        ReadExact(fs, index, indexLength);

        var p = new Payload { Path = exe, StubLength = stub };
        long offset = stub;
        string version = "";
        int lc = 3, lp = 0, pb = 2, dict = 1 << 24;
        foreach (var line in Encoding.UTF8.GetString(index).Split('\n'))
        {
            var f = line.TrimEnd('\r').Split('\t');
            switch (f[0])
            {
                case "version": version = f[1]; break;
                case "lzma":
                    lc = int.Parse(f[1]); lp = int.Parse(f[2]); pb = int.Parse(f[3]);
                    dict = int.Parse(f[4], CultureInfo.InvariantCulture);
                    break;
                case "block":
                    long raw = long.Parse(f[1]), len = long.Parse(f[2]);
                    p.Blocks.Add(new Block(offset, raw, len, f[3]));
                    offset += len;
                    break;
                case "file":
                    p.Files.Add(new Entry(int.Parse(f[1]), long.Parse(f[2]), f[3]));
                    break;
            }
        }
        p.Version = version;
        p.Lc = lc; p.Lp = lp; p.Pb = pb; p.Dict = dict;
        return p;
    }

    private static void ReadExact(Stream s, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buffer, read, count - read);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
    }

    /// <summary>
    /// Descomprime todo en <paramref name="target"/> (los bloques en paralelo). Cada bloque se
    /// comprueba con su SHA-256; si uno no coincide, se lanza una excepción.
    /// </summary>
    public void Extract(string target, Action<long> progress, CancellationToken cancel)
    {
        long done = 0;
        var errors = new List<Exception>();
        var byBlock = Files.GroupBy(f => f.Block).ToDictionary(g => g.Key, g => g.ToList());
        // Cada descompresor usa la ventana entera en memoria: no más hilos que núcleos.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount), CancellationToken = cancel };
        Parallel.For(0, Blocks.Count, options, i =>
        {
            var block = Blocks[i];
            using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            fs.Seek(block.Offset, SeekOrigin.Begin);
            using var sha = SHA256.Create();
            var files = byBlock.TryGetValue(i, out var list) ? list : new List<Entry>();
            using (var writer = new SplitWriter(target, files, sha, n =>
                   {
                       cancel.ThrowIfCancellationRequested();
                       progress(Interlocked.Add(ref done, n));
                   }))
            {
                new LzmaDecoder(fs, Lc, Lp, Pb, Dict, block.RawLength).Decode(writer, block.RawLength);
                writer.Finish();
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            var hash = BitConverter.ToString(sha.Hash).Replace("-", "");
            if (!hash.Equals(block.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"El bloque {i} del instalador está dañado (SHA-256 no coincide)");
        });
    }

    /// <summary>Reparte lo que sale del descompresor entre los archivos del bloque, en orden.</summary>
    private sealed class SplitWriter : Stream
    {
        private readonly string _root;
        private readonly List<Entry> _files;
        private readonly HashAlgorithm _sha;
        private readonly Action<long> _progress;
        private int _index = -1;
        private long _left;
        private FileStream _current;

        public SplitWriter(string root, List<Entry> files, HashAlgorithm sha, Action<long> progress)
        {
            _root = root; _files = files; _sha = sha; _progress = progress;
            Next();
        }

        private void Next()
        {
            _current?.Dispose();
            _current = null;
            while (++_index < _files.Count)
            {
                var e = _files[_index];
                var path = System.IO.Path.Combine(_root, e.Path);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                if (e.Length == 0)
                {
                    File.Create(path).Dispose();
                    continue;
                }
                _current = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
                _current.SetLength(e.Length);
                _left = e.Length;
                return;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _sha.TransformBlock(buffer, offset, count, null, 0);
            _progress(count);
            while (count > 0)
            {
                if (_current == null) throw new InvalidDataException("El instalador trae más datos de los esperados");
                int n = (int)Math.Min(count, _left);
                _current.Write(buffer, offset, n);
                offset += n; count -= n; _left -= n;
                if (_left == 0) Next();
            }
        }

        public void Finish()
        {
            if (_current != null) throw new InvalidDataException("El instalador está incompleto");
        }

        protected override void Dispose(bool disposing)
        {
            _current?.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
