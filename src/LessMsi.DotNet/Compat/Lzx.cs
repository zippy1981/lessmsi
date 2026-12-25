// LZX decompression as cabinets use it ([MS-PATCH] section 2 describes the format).
using System;
using System.Collections.Generic;
using System.IO;

namespace LibMSPackN
{
    internal sealed class LzxDecoder
    {
        private const int FrameSize = 32768;
        private const int Verbatim = 1, Aligned = 2, Uncompressed = 3;

        private static readonly int[] ExtraBits = new int[51];
        private static readonly int[] PositionBase = new int[51];

        static LzxDecoder()
        {
            for (var slot = 0; slot < ExtraBits.Length; slot++)
            {
                ExtraBits[slot] = slot < 4 ? 0 : Math.Min(17, slot / 2 - 1);
                if (slot > 0)
                    PositionBase[slot] = PositionBase[slot - 1] + (1 << ExtraBits[slot - 1]);
            }
        }

        private readonly Func<byte[]> _nextInput;
        private byte[] _input = Array.Empty<byte>();
        private int _inputPosition;
        private readonly Queue<int> _pushedBack = new Queue<int>(2);
        private uint _bits;
        private int _bitCount;

        private readonly byte[] _window;
        private int _windowPosition;
        private long _written;
        private int _r0 = 1, _r1 = 1, _r2 = 1;

        private readonly byte[] _mainLengths;
        private readonly byte[] _lengthLengths = new byte[249];
        private Huffman _main, _length, _aligned;

        private int _blockType, _blockRemaining, _blockSize;
        private bool _headerRead;
        private int _intelSize;
        private int _frame;

        /// <param name="windowBits">15 to 21, from the folder's compression type.</param>
        /// <param name="nextInput">Returns the next data block of the folder.</param>
        public LzxDecoder(int windowBits, Func<byte[]> nextInput)
        {
            if (windowBits < 15 || windowBits > 21)
                throw new InvalidDataException("Unsupported LZX window size.");
            var slots = windowBits == 20 ? 42 : windowBits == 21 ? 50 : windowBits * 2;
            _window = new byte[1 << windowBits];
            _mainLengths = new byte[256 + slots * 8];
            _nextInput = nextInput;
        }

        /// <summary>Hands over a data block that was read before the decoder asked for it.</summary>
        public void Feed(byte[] input)
        {
            var left = _input.AsSpan(_inputPosition).ToArray();
            _input = left.Length == 0 ? input : [.. left, .. input];
            _inputPosition = 0;
        }

        /// <summary>Decompresses the next frame, which is <paramref name="size"/> bytes and at most 32 KiB.</summary>
        public byte[] DecodeFrame(int size)
        {
            if (!_headerRead)
            {
                if (ReadBits(1) == 1)
                    _intelSize = (int)((uint)ReadBits(16) << 16 | (uint)ReadBits(16));
                _headerRead = true;
            }

            var done = 0;
            while (done < size)
            {
                if (_blockRemaining == 0)
                    ReadBlockHeader();

                var run = Math.Min(_blockRemaining, size - done);
                var produced = _blockType == Uncompressed ? CopyRaw(run) : DecodeSymbols(run);
                if (produced > _blockRemaining)
                    throw new InvalidDataException("Corrupt LZX data: a match overruns its block.");
                _blockRemaining -= produced;
                done += produced;
            }
            if (done != size)
                throw new InvalidDataException("Corrupt LZX data: a match overruns its frame.");

            // The next frame starts on a 16-bit boundary.
            _bitCount -= _bitCount % 16;

            var output = new byte[size];
            var start = (_windowPosition - size) & (_window.Length - 1);
            for (var i = 0; i < size; i++)
                output[i] = _window[(start + i) & (_window.Length - 1)];
            if (_intelSize != 0 && _frame < 32768)
                UndoCallTranslation(output, (int)_written);
            _written += size;
            _frame++;
            return output;
        }

        // The compressor may store the targets of x86 CALL instructions as absolute addresses.
        private void UndoCallTranslation(byte[] data, int position)
        {
            for (var i = 0; i < data.Length - 10;)
            {
                if (data[i] != 0xE8)
                {
                    i++;
                    continue;
                }
                var current = position + i;
                var absolute = BitConverter.ToInt32(data, i + 1);
                if (absolute >= -current && absolute < _intelSize)
                {
                    var relative = absolute >= 0 ? absolute - current : absolute + _intelSize;
                    BitConverter.GetBytes(relative).CopyTo(data, i + 1);
                }
                i += 5;
            }
        }

        private void ReadBlockHeader()
        {
            // An uncompressed block of odd length is followed by a padding byte.
            if (_blockType == Uncompressed && (_blockSize & 1) != 0)
                ReadByte();

            _blockType = ReadBits(3);
            _blockSize = _blockRemaining = ReadBits(16) << 8 | ReadBits(8);

            if (_blockType == Aligned)
            {
                var lengths = new byte[8];
                for (var i = 0; i < lengths.Length; i++)
                    lengths[i] = (byte)ReadBits(3);
                _aligned = new Huffman(lengths);
            }
            if (_blockType == Aligned || _blockType == Verbatim)
            {
                ReadLengths(_mainLengths, 0, 256);
                ReadLengths(_mainLengths, 256, _mainLengths.Length);
                _main = new Huffman(_mainLengths);
                ReadLengths(_lengthLengths, 0, _lengthLengths.Length);
                _length = new Huffman(_lengthLengths);
            }
            else if (_blockType == Uncompressed)
            {
                AlignForRawBytes();
                _r0 = ReadRawInt();
                _r1 = ReadRawInt();
                _r2 = ReadRawInt();
            }
            else
                throw new InvalidDataException("Corrupt LZX data: unknown block type.");
        }

        // Code lengths are sent as differences from the previous block, themselves Huffman coded.
        private void ReadLengths(byte[] lengths, int first, int last)
        {
            var preLengths = new byte[20];
            for (var i = 0; i < preLengths.Length; i++)
                preLengths[i] = (byte)ReadBits(4);
            var pre = new Huffman(preLengths);

            for (var i = first; i < last;)
            {
                var symbol = Decode(pre);
                int repeat = 1, value = 0;
                if (symbol == 17)
                    repeat = ReadBits(4) + 4;
                else if (symbol == 18)
                    repeat = ReadBits(5) + 20;
                else
                {
                    if (symbol == 19)
                    {
                        repeat = ReadBits(1) + 4;
                        symbol = Decode(pre);
                    }
                    value = (lengths[i] - symbol + 17) % 17;
                }
                while (repeat-- > 0 && i < lengths.Length)
                    lengths[i++] = (byte)value;
            }
        }

        private int DecodeSymbols(int run)
        {
            var produced = 0;
            var mask = _window.Length - 1;
            while (produced < run)
            {
                var symbol = Decode(_main);
                if (symbol < 256)
                {
                    _window[_windowPosition] = (byte)symbol;
                    _windowPosition = (_windowPosition + 1) & mask;
                    produced++;
                    continue;
                }

                symbol -= 256;
                var length = symbol & 7;
                if (length == 7)
                    length += Decode(_length);
                length += 2;

                var offset = ReadOffset(symbol >> 3);
                for (var i = 0; i < length; i++)
                {
                    _window[_windowPosition] = _window[(_windowPosition - offset) & mask];
                    _windowPosition = (_windowPosition + 1) & mask;
                }
                produced += length;
            }
            return produced;
        }

        // Slots 0 to 2 reuse one of the last three offsets.
        private int ReadOffset(int slot)
        {
            int offset;
            switch (slot)
            {
                case 0:
                    return _r0;
                case 1:
                    offset = _r1;
                    _r1 = _r0;
                    return _r0 = offset;
                case 2:
                    offset = _r2;
                    _r2 = _r0;
                    return _r0 = offset;
            }

            var extra = ExtraBits[slot];
            offset = PositionBase[slot] - 2;
            if (_blockType == Aligned && extra >= 3)
            {
                offset += ReadBits(extra - 3) << 3;
                offset += Decode(_aligned);
            }
            else
                offset += ReadBits(extra);

            _r2 = _r1;
            _r1 = _r0;
            return _r0 = offset;
        }

        private int CopyRaw(int run)
        {
            for (var i = 0; i < run; i++)
            {
                _window[_windowPosition] = (byte)ReadByte();
                _windowPosition = (_windowPosition + 1) & (_window.Length - 1);
            }
            return run;
        }

        private int ReadByte()
        {
            if (_pushedBack.Count > 0)
                return _pushedBack.Dequeue();
            while (_inputPosition >= _input.Length)
            {
                var next = _nextInput();
                if (next == null)
                    return -1;
                _input = next;
                _inputPosition = 0;
            }
            return _input[_inputPosition++];
        }

        private int ReadRawInt()
        {
            var value = 0;
            for (var i = 0; i < 4; i++)
                value |= ReadRawByte() << (8 * i);
            return value;
        }

        private int ReadRawByte()
        {
            var value = ReadByte();
            if (value < 0)
                throw new InvalidDataException("Corrupt LZX data: it ends early.");
            return value;
        }

        // The bit stream is a series of little-endian 16-bit words, read from the top bit down.
        private void Ensure(int count)
        {
            while (_bitCount < count)
            {
                var low = ReadByte();
                var high = ReadByte();
                // Looking ahead past the last symbol is normal, so the end reads as zeros.
                var word = (uint)(Math.Max(low, 0) | Math.Max(high, 0) << 8);
                _bits = _bits << 16 | word;
                _bitCount += 16;
            }
        }

        private int ReadBits(int count)
        {
            if (count == 0)
                return 0;
            if (count > 16)
                return ReadBits(count - 16) << 16 | ReadBits(16);
            Ensure(count);
            _bitCount -= count;
            return (int)(_bits >> _bitCount) & ((1 << count) - 1);
        }

        // Raw bytes start after 1 to 16 padding bits. A whole word that was only looked ahead at
        // goes back to the input.
        private void AlignForRawBytes()
        {
            Ensure(1);
            if (_bitCount > 16)
            {
                _pushedBack.Enqueue((int)(_bits & 0xff));
                _pushedBack.Enqueue((int)(_bits >> 8 & 0xff));
            }
            _bitCount = 0;
        }

        private int Decode(Huffman tree)
        {
            Ensure(16);
            var peek = (int)(_bits >> (_bitCount - 16)) & 0xffff;
            var entry = tree.Table[peek];
            if (entry == 0)
                throw new InvalidDataException("Corrupt LZX data: invalid Huffman code.");
            _bitCount -= entry & 0x1f;
            return entry >> 5;
        }

        /// <summary>A canonical Huffman code as a lookup table of (symbol &lt;&lt; 5 | length).</summary>
        private sealed class Huffman
        {
            public readonly int[] Table = new int[1 << 16];

            public Huffman(byte[] lengths)
            {
                var next = 0;
                for (var length = 1; length <= 16; length++)
                {
                    for (var symbol = 0; symbol < lengths.Length; symbol++)
                    {
                        if (lengths[symbol] != length)
                            continue;
                        var span = 1 << (16 - length);
                        if (next + span > Table.Length)
                            throw new InvalidDataException("Corrupt LZX data: oversubscribed Huffman code.");
                        Array.Fill(Table, symbol << 5 | length, next, span);
                        next += span;
                    }
                }
            }
        }
    }
}
