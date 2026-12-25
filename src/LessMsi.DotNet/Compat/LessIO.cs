// The part of the LessIO package that lessmsi uses, over System.IO. LessIO exists to get past
// MAX_PATH with Win32 calls, which modern .NET already does.
using System.IO;

namespace LessIO
{
    public struct Path
    {
        public Path(string path)
        {
            PathString = path;
        }

        public string PathString { get; }
        public string FullPathString => IsEmpty ? PathString : System.IO.Path.GetFullPath(PathString);
        public bool IsEmpty => string.IsNullOrEmpty(PathString);
        public bool IsPathRooted => System.IO.Path.IsPathRooted(PathString);
        public bool Exists => File.Exists(PathString) || Directory.Exists(PathString);
        public Path Parent => new Path(System.IO.Path.GetDirectoryName(FullPathString));

        public override string ToString() => PathString;
        public override bool Equals(object obj) => obj is Path other && FullPathString == other.FullPathString;
        public override int GetHashCode() => FullPathString?.GetHashCode() ?? 0;

        public static Path Combine(params string[] parts) => new Path(System.IO.Path.Combine(parts));
        public static Path Combine(Path first, params string[] parts)
        {
            var result = first.PathString;
            foreach (var part in parts)
                result = System.IO.Path.Combine(result, part);
            return new Path(result);
        }

        public static string GetFileName(string path) => System.IO.Path.GetFileName(path);
        public static string GetDirectoryName(string path) => System.IO.Path.GetDirectoryName(path);
    }

    public static class FileSystem
    {
        public static bool Exists(Path path) => path.Exists;
        public static void CreateDirectory(Path path) => Directory.CreateDirectory(path.PathString);
        public static void Copy(Path source, Path destination) => File.Copy(source.PathString, destination.PathString, true);
        public static Stream CreateFile(Path path) => File.Create(path.PathString);

        public static void RemoveFile(Path path, bool forceRemoval)
        {
            if (forceRemoval && File.Exists(path.PathString))
                File.SetAttributes(path.PathString, FileAttributes.Normal);
            File.Delete(path.PathString);
        }
    }
}
