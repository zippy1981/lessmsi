// Managed cabinet extraction with the part of the libmspackn API that lessmsi uses
// ([MS-CAB] describes the format). libmspackn.dll and mspack.dll are 32-bit only.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace LibMSPackN
{
    [Flags]
    public enum MSCabinetFlags
    {
        MSCAB_HDR_PREVCAB = 1,
        MSCAB_HDR_NEXTCAB = 2,
    }

    public sealed class MSCompressedFile
    {
        private MSCabinet _cabinet;

        /// <summary>The cabinet whose Close releases this file's handles.</summary>
        internal MSCabinet Owner
        {
            set => _cabinet = value;
        }

        internal MSCompressedFile(MSCabinet cabinet)
        {
            _cabinet = cabinet;
        }

        public string Filename { get; internal set; }
        internal uint Length { get; set; }
        internal uint Offset { get; set; }
        internal MSCabinet.Folder Folder { get; set; }
        internal DateTime? Modified { get; set; }

        public void ExtractTo(string path)
        {
            using (var output = File.Create(path))
                _cabinet.Extract(this, output);
            if (Modified.HasValue)
            {
                File.SetCreationTime(path, Modified.Value);
                File.SetLastWriteTime(path, Modified.Value);
            }
        }
    }

    public sealed class MSCabinet
    {
        private const int FlagReservePresent = 4;
        private const int ContinuedFromPrevious = 0xFFFD, ContinuedToNext = 0xFFFE, ContinuedBoth = 0xFFFF;

        internal struct Block
        {
            public string Path;
            public long Offset;
            public int Reserve;
        }

        internal sealed class Folder
        {
            public int CompressionType;
            public readonly List<Block> Blocks = new List<Block>();
        }

        private readonly List<Folder> _folders = new List<Folder>();
        private readonly List<MSCompressedFile> _files = new List<MSCompressedFile>();
        private readonly List<(int Index, MSCompressedFile File)> _entries = new List<(int, MSCompressedFile)>();
        private FolderStream _open;

        public MSCabinet(string path)
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);

            if (stream.Length < 36 || reader.ReadUInt32() != 0x4643534D) // "MSCF"
                throw new InvalidDataException($"\"{path}\" is not a cabinet.");
            stream.Position = 16;
            var filesOffset = reader.ReadUInt32();
            stream.Position = 26;
            int folderCount = reader.ReadUInt16();
            int fileCount = reader.ReadUInt16();
            Flags = (MSCabinetFlags)reader.ReadUInt16();
            stream.Position += 4;

            int folderReserve = 0, dataReserve = 0;
            if (((int)Flags & FlagReservePresent) != 0)
            {
                int headerReserve = reader.ReadUInt16();
                folderReserve = reader.ReadByte();
                dataReserve = reader.ReadByte();
                stream.Position += headerReserve;
            }
            if ((Flags & MSCabinetFlags.MSCAB_HDR_PREVCAB) != 0)
            {
                PrevName = ReadName(reader, false);
                ReadName(reader, false);
            }
            if ((Flags & MSCabinetFlags.MSCAB_HDR_NEXTCAB) != 0)
            {
                NextName = ReadName(reader, false);
                ReadName(reader, false);
            }

            for (var i = 0; i < folderCount; i++)
            {
                long offset = reader.ReadUInt32();
                int blocks = reader.ReadUInt16();
                var folder = new Folder { CompressionType = reader.ReadUInt16() };
                stream.Position += folderReserve;

                var after = stream.Position;
                // A cabinet that was cut short still gives up the files before the cut.
                for (var b = 0; b < blocks && offset + 8 <= stream.Length; b++)
                {
                    folder.Blocks.Add(new Block { Path = path, Offset = offset, Reserve = dataReserve });
                    stream.Position = offset + 4;
                    offset += 8 + dataReserve + reader.ReadUInt16();
                }
                stream.Position = after;
                _folders.Add(folder);
            }

            stream.Position = filesOffset;
            for (var i = 0; i < fileCount; i++)
            {
                var file = new MSCompressedFile(this) { Length = reader.ReadUInt32(), Offset = reader.ReadUInt32() };
                int index = reader.ReadUInt16();
                int date = reader.ReadUInt16();
                int time = reader.ReadUInt16();
                var attributes = reader.ReadUInt16();
                file.Filename = ReadName(reader, (attributes & 0x80) != 0);
                file.Modified = FromDos(date, time);

                if (index == ContinuedFromPrevious || index == ContinuedBoth)
                    file.Folder = _folders[0];
                else if (index == ContinuedToNext)
                    file.Folder = _folders[^1];
                else if (index < _folders.Count)
                    file.Folder = _folders[index];
                else
                    throw new InvalidDataException($"\"{path}\" names a folder it doesn't have.");
                _entries.Add((index, file));
                _files.Add(file);
            }
        }

        public MSCabinetFlags Flags { get; private set; }
        public string PrevName { get; }
        public string NextName { get; private set; }

        /// <summary>Joins the next cabinet of a set, so files that span the two can be read.</summary>
        public void Append(MSCabinet next)
        {
            var last = _folders[^1];
            var first = next._folders[0];
            var continues = next._entries.Any(e => e.Index == ContinuedFromPrevious || e.Index == ContinuedBoth);
            if (continues)
            {
                if (last.CompressionType != first.CompressionType)
                    throw new InvalidDataException("The cabinets of the set don't fit together.");
                last.Blocks.AddRange(first.Blocks);
            }
            _folders.AddRange(next._folders.Skip(continues ? 1 : 0));

            foreach (var (index, file) in next._entries)
            {
                // Already listed by the cabinet the file starts in.
                if (index == ContinuedFromPrevious || index == ContinuedBoth)
                    continue;
                if (continues && file.Folder == first)
                    file.Folder = last;
                // Otherwise extracting it opens files that closing this cabinet never releases.
                file.Owner = this;
                _entries.Add((index, file));
                _files.Add(file);
            }
            NextName = next.NextName;
        }

        public IEnumerable<MSCompressedFile> GetFiles() => _files;

        public void Close(bool throwOnError)
        {
            _open?.Dispose();
            _open = null;
        }

        internal void Extract(MSCompressedFile file, Stream output)
        {
            // A folder is one compressed stream, so going backwards means starting over.
            if (_open == null || _open.Folder != file.Folder || _open.Position > file.Offset)
            {
                _open?.Dispose();
                _open = new FolderStream(file.Folder);
            }
            _open.CopyTo(file.Offset, file.Length, output);
        }

        private static string ReadName(BinaryReader reader, bool utf8)
        {
            var bytes = new List<byte>();
            for (var b = reader.ReadByte(); b != 0; b = reader.ReadByte())
                bytes.Add(b);
            if (utf8)
                return Encoding.UTF8.GetString(bytes.ToArray());
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252).GetString(bytes.ToArray());
        }

        private static DateTime? FromDos(int date, int time)
        {
            try
            {
                return new DateTime(1980 + (date >> 9), (date >> 5) & 15, date & 31,
                    time >> 11, (time >> 5) & 63, (time & 31) * 2, DateTimeKind.Local);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        private sealed class FolderStream : IDisposable
        {
            private readonly Dictionary<string, FileStream> _cabinets = new Dictionary<string, FileStream>();
            private readonly LzxDecoder _lzx;
            private readonly int _method;
            private int _nextBlock;
            private byte[] _data = Array.Empty<byte>();
            private long _dataStart;
            private byte[] _history = Array.Empty<byte>();

            public FolderStream(Folder folder)
            {
                Folder = folder;
                _method = folder.CompressionType & 0x0f;
                if (_method == 3)
                    _lzx = new LzxDecoder((folder.CompressionType >> 8) & 0x1f, NextLzxInput);
                else if (_method > 1)
                    throw new NotSupportedException("Quantum compressed cabinets are not supported.");
            }

            public Folder Folder { get; }

            /// <summary>Folder offset of the decompressed block that is held.</summary>
            public long Position => _dataStart;

            public void CopyTo(long offset, long length, Stream output)
            {
                while (length > 0)
                {
                    while (offset >= _dataStart + _data.Length)
                        NextBlock();
                    var start = (int)(offset - _dataStart);
                    var count = (int)Math.Min(length, _data.Length - start);
                    output.Write(_data, start, count);
                    offset += count;
                    length -= count;
                }
            }

            // The LZX decoder pulls its input itself and may look into the following block, so
            // each block's decompressed size is queued as the block is read.
            private readonly Queue<int> _sizes = new Queue<int>();

            private byte[] NextLzxInput()
            {
                if (_nextBlock >= Folder.Blocks.Count)
                    return null;
                var (input, size) = ReadBlock();
                _sizes.Enqueue(size);
                return input;
            }

            private void NextBlock()
            {
                _dataStart += _data.Length;
                if (_method == 3)
                {
                    if (_sizes.Count == 0)
                        _lzx.Feed(NextLzxInput() ?? throw Truncated());
                    _data = _lzx.DecodeFrame(_sizes.Dequeue());
                    return;
                }

                if (_nextBlock >= Folder.Blocks.Count)
                    throw Truncated();
                var (block, length) = ReadBlock();
                _data = _method == 0 ? block : Inflate(block, length);
            }

            private static InvalidDataException Truncated() =>
                new InvalidDataException("The cabinet ends before the file does.");

            // Returns a block's compressed bytes and decompressed size. A block that is split
            // between two cabinets has size 0 in the first one.
            private (byte[] Input, int Size) ReadBlock()
            {
                var input = new MemoryStream();
                int size;
                do
                {
                    if (_nextBlock >= Folder.Blocks.Count)
                        throw Truncated();
                    var block = Folder.Blocks[_nextBlock++];
                    if (!_cabinets.TryGetValue(block.Path, out var cabinet))
                        _cabinets[block.Path] = cabinet = File.OpenRead(block.Path);

                    cabinet.Position = block.Offset;
                    var header = new byte[8];
                    cabinet.ReadExactly(header);
                    var expected = BinaryPrimitives.ReadUInt32LittleEndian(header);
                    var compressed = new byte[BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4))];
                    size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
                    cabinet.Position += block.Reserve;
                    if (cabinet.ReadAtLeast(compressed, compressed.Length, false) < compressed.Length)
                        throw Truncated();

                    if (expected != 0 && Checksum(header.AsSpan(4), Checksum(compressed, 0)) != expected)
                        throw new InvalidDataException($"Checksum mismatch in \"{block.Path}\".");
                    input.Write(compressed);
                } while (size == 0);
                return (input.ToArray(), size);
            }

            private static uint Checksum(ReadOnlySpan<byte> data, uint seed)
            {
                while (data.Length >= 4)
                {
                    seed ^= BinaryPrimitives.ReadUInt32LittleEndian(data);
                    data = data.Slice(4);
                }
                uint tail = 0;
                foreach (var b in data)
                    tail = tail << 8 | b;
                return seed ^ tail;
            }

            // MSZIP is deflate that may refer back into the previous block. DeflateStream takes no
            // dictionary, so the previous block goes in front as a stored (uncompressed) block.
            private byte[] Inflate(byte[] input, int size)
            {
                if (input.Length < 2 || input[0] != 'C' || input[1] != 'K')
                    throw new InvalidDataException("Corrupt MSZIP block.");

                var primed = new MemoryStream();
                if (_history.Length > 0)
                {
                    var header = new byte[5];
                    BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(1), (ushort)_history.Length);
                    BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(3), (ushort)~_history.Length);
                    primed.Write(header);
                    primed.Write(_history);
                }
                primed.Write(input, 2, input.Length - 2);
                primed.Position = 0;

                var output = new byte[_history.Length + size];
                using (var deflate = new DeflateStream(primed, CompressionMode.Decompress))
                    deflate.ReadExactly(output);
                _history = output.AsSpan(_history.Length).ToArray();
                return _history;
            }

            public void Dispose()
            {
                foreach (var cabinet in _cabinets.Values)
                    cabinet.Dispose();
            }
        }
    }
}
