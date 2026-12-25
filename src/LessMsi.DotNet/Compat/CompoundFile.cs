// Replaces OleStorage\OleStorageFile.cs, which reaches into an internal class of .NET
// Framework's WindowsBase.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OpenMcdf;

namespace System.IO.Packaging
{
    /// <summary>A stream in the root storage of a compound file.</summary>
    public class StreamInfo
    {
        private readonly byte[] _data;

        internal StreamInfo(string name, byte[] data)
        {
            Name = name;
            _data = data;
        }

        public string Name { get; }

        public Stream GetStream() => new MemoryStream(_data, false);

        public Stream GetStream(FileMode mode, FileAccess access) => GetStream();
    }
}

namespace LessMsi.OleStorage
{
    using System.IO.Packaging;

    public sealed class OleStorageFile : IDisposable
    {
        private readonly List<StreamInfo> _streams = new List<StreamInfo>();

        public OleStorageFile(LessIO.Path oleStorageFilePath)
        {
            using var root = RootStorage.OpenRead(oleStorageFilePath.FullPathString);
            foreach (var entry in root.EnumerateEntries().Where(e => e.Type == EntryType.Stream))
            {
                using var stream = root.OpenStream(entry.Name);
                var data = new byte[stream.Length];
                // Some installers, VBRuntime.msi for one, declare a stream longer than its sectors.
                // Windows returns what is there.
                var read = stream.ReadAtLeast(data, data.Length, false);
                Array.Resize(ref data, read);
                _streams.Add(new StreamInfo(entry.Name, data));
            }
        }

        public StreamInfo[] GetStreams() => _streams.ToArray();

        public void Dispose()
        {
        }

        public static bool IsCabStream(StreamInfo si)
        {
            if (si == null)
                throw new ArgumentNullException(nameof(si));
            using var bits = si.GetStream();
            return IsCabStream(bits);
        }

        internal static bool IsCabStream(Stream bits)
        {
            var header = new byte[4];
            var read = bits.ReadAtLeast(header, header.Length, false);
            bits.Seek(0, SeekOrigin.Begin);
            return read == header.Length && header.AsSpan().SequenceEqual("MSCF"u8);
        }

        /// <summary>MSI packs two characters of a stream name into one UTF-16 code unit.</summary>
        public static string DecodeName(string name)
        {
            const string alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz._";
            var result = new StringBuilder(name.Length * 2);
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (c >= 0x3800 && c < 0x4800)
                {
                    result.Append(alphabet[(c - 0x3800) & 0x3f]);
                    result.Append(alphabet[((c - 0x3800) >> 6) & 0x3f]);
                }
                else if (c >= 0x4800 && c < 0x4840)
                    result.Append(alphabet[c - 0x4800]);
                else if (!(i == 0 && (c == 0x4840 || c == 0x5)))
                    result.Append(c);
            }
            return result.ToString();
        }
    }
}
