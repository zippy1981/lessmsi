// Stand-in until managed cabinet extraction lands: listing and version work, extraction doesn't.
using System;
using System.Collections.Generic;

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
        public string Filename => throw new NotSupportedException();
        public void ExtractTo(string path) => throw new NotSupportedException();
    }

    public sealed class MSCabinet
    {
        public MSCabinet(string path) => throw new NotSupportedException("This build cannot extract cabinets yet.");
        public MSCabinetFlags Flags => 0;
        public string NextName => null;
        public string PrevName => null;
        public void Append(MSCabinet next) => throw new NotSupportedException();
        public IEnumerable<MSCompressedFile> GetFiles() => throw new NotSupportedException();
        public void Close(bool throwOnError) { }
    }
}
