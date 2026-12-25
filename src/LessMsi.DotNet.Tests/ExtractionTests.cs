using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using LessMsi.Msi;
using Xunit;

namespace LessMsi.DotNet.Tests
{
    public class ExtractionTests
    {
        private static readonly string TestFiles = Path.Combine(AppContext.BaseDirectory, "TestFiles");

        [Theory]
        [InlineData("NUnit-2.5.2.9222.msi")]
        [InlineData("IviNetSharedComponents32_Fx20_1.3.0.msi")]
        [InlineData("X86 Debuggers And Tools-x86_en-us.msi")]
        [InlineData("msi_with_external_cab.msi")]
        [InlineData("putty-0.68-installer.msi")]
        [InlineData("python-2.7.3.msi")]
        [InlineData("vcredist.msi")]
        public void ExtractsWhatTheFrameworkBuildExtracts(string msi)
        {
            var output = Extract(msi);
            try
            {
                var actual = Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories)
                    .Select(f => Describe(Path.GetRelativePath(output, f).Replace('\\', '/'),
                        new FileInfo(f).Length, File.GetLastWriteTime(f)))
                    .OrderBy(x => x, StringComparer.Ordinal);

                Assert.Equal(Expected(msi), actual);
            }
            finally
            {
                Directory.Delete(output, true);
            }
        }

        [Fact]
        public void ReportsACabinetThatIsCutShort()
        {
            // The second cabinet in this package is shorter than it says, so upstream skips it.
            var output = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            try
            {
                var error = Assert.Throws<InvalidDataException>(() => ExtractTo("VBRuntime.msi", output));

                Assert.Contains("ends before", error.Message);
                var spanning = Directory.EnumerateFiles(output, "MSVBVM60.DLL", SearchOption.AllDirectories).Single();
                Assert.Equal(1388544, new FileInfo(spanning).Length);
            }
            finally
            {
                Directory.Delete(output, true);
            }
        }

        private static void ExtractTo(string msi, string output) =>
            Wixtracts.ExtractFiles(new LessIO.Path(Path.Combine(TestFiles, "MsiInput", msi)), output);

        private static string Extract(string msi)
        {
            var output = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            ExtractTo(msi, output);
            return output;
        }

        private static string Describe(string path, long size, DateTime modified) =>
            string.Create(CultureInfo.InvariantCulture, $"{path}|{size}|{modified:s}");

        // Expected listings hold full paths from the machine that made them. Everything up to the
        // "SourceDir" folder's parent is that machine's output directory.
        private static IEnumerable<string> Expected(string msi)
        {
            var rows = File.ReadAllLines(Path.Combine(TestFiles, "ExpectedOutput", msi + ".expected.csv"))
                .Skip(1)
                .Where(line => line.Length > 0)
                .Select(line => line.Split(',').Select(cell => cell.Trim('"')).ToArray())
                .ToList();
            var first = rows.Select(r => r[0]).First(p => p.Contains(@"\SourceDir\"));
            var prefix = first.Substring(0, first.IndexOf(@"\SourceDir\", StringComparison.Ordinal) + 1);

            // A path may itself contain commas, so the other columns are counted from the end.
            return rows
                .Select(r => Describe(
                    string.Join(",", r.Take(r.Length - 4)).Substring(prefix.Length).Replace('\\', '/'),
                    long.Parse(r[^4], CultureInfo.InvariantCulture),
                    DateTime.Parse(r[^2], CultureInfo.InvariantCulture)))
                .OrderBy(x => x, StringComparer.Ordinal);
        }
    }
}
