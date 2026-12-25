// A read-only, managed implementation of the few WiX "Database, View, Record" calls that
// lessmsi makes, so that msi.dll isn't needed.
//
// An MSI database is a compound file. Every string is kept once, in _StringPool (lengths) and
// _StringData (bytes). _Tables and _Columns describe the other tables, and each table is one
// stream that stores its cells column by column.
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LessMsi.OleStorage;

namespace Microsoft.Tools.WindowsInstallerXml.Msi
{
    [Flags]
    public enum OpenDatabase
    {
        ReadOnly = 0,
    }

    public sealed class Database : IDisposable
    {
        private const int TypeSizeMask = 0x00ff;
        private const int TypeLocalizable = 0x0200;
        private const int TypeString = 0x0800;
        private const int TypeNullable = 0x1000;
        private const int TypeValid = 0x0100;

        private sealed class Column
        {
            public string Name;
            public int Type;

            public bool IsBinary => (Type & ~(TypeNullable | 0x2000)) == (TypeString | TypeValid);
            public bool IsString => (Type & TypeString) != 0 && !IsBinary;
            public bool IsKey => (Type & 0x2000) != 0;

            public string TypeId
            {
                get
                {
                    var letter = IsBinary ? 'v' : !IsString ? 'i' : (Type & TypeLocalizable) != 0 ? 'l' : 's';
                    if ((Type & TypeNullable) != 0)
                        letter = char.ToUpperInvariant(letter);
                    return letter + (IsBinary ? "0" : (Type & TypeSizeMask).ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        private static readonly Regex Select = new Regex(
            @"^SELECT \* FROM `(?<table>[^`]+)`( WHERE `Name` = '(?<name>.*)')?$", RegexOptions.IgnoreCase);

        private readonly Dictionary<string, byte[]> _tableStreams = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _otherStreams = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<Column>> _columns = new Dictionary<string, List<Column>>(StringComparer.Ordinal);
        private readonly List<string> _tables = new List<string>();
        private string[] _strings;
        private int _stringRefSize;

        public Database(string path, OpenDatabase mode)
        {
            try
            {
                ReadStreams(path);
                ReadStringPool();
                ReadSchema();
            }
            catch (Exception e) when (e is ArgumentException || e is IndexOutOfRangeException || e is OpenMcdf.FileFormatException)
            {
                throw new InvalidDataException($"\"{path}\" is not a readable MSI database.", e);
            }
        }

        private void ReadStreams(string path)
        {
            using var storage = new OleStorageFile(new LessIO.Path(path));
            foreach (var stream in storage.GetStreams())
            {
                using var data = (MemoryStream)stream.GetStream();
                // 0x4840 marks the streams that hold tables.
                var target = stream.Name.Length > 0 && stream.Name[0] == 0x4840 ? _tableStreams : _otherStreams;
                target[OleStorageFile.DecodeName(stream.Name)] = data.ToArray();
            }
        }

        private void ReadStringPool()
        {
            var pool = _tableStreams["_StringPool"];
            var data = _tableStreams["_StringData"];
            ushort Word(int index) => BinaryPrimitives.ReadUInt16LittleEndian(pool.AsSpan(index * 2));

            var codePage = Word(0) | (Word(1) & 0x7fff) << 16;
            _stringRefSize = (Word(1) & 0x8000) != 0 ? 3 : 2;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var encoding = Encoding.GetEncoding(codePage == 0 ? 1252 : codePage);

            var strings = new List<string> { "" };
            var offset = 0;
            var entries = pool.Length / 4;
            for (var i = 1; i < entries; i++)
            {
                int length = Word(i * 2);
                var references = Word(i * 2 + 1);
                if (length == 0 && references != 0)
                {
                    // Longer than 64 KiB: the next entry holds the real length.
                    i++;
                    length = Word(i * 2) | Word(i * 2 + 1) << 16;
                }
                strings.Add(encoding.GetString(data, offset, length));
                offset += length;
            }
            _strings = strings.ToArray();
        }

        private void ReadSchema()
        {
            var tableNames = new List<Column> { new Column { Name = "Name", Type = TypeValid | TypeString | 64 | 0x2000 } };
            var columnColumns = new List<Column>
            {
                new Column { Name = "Table", Type = TypeValid | TypeString | 64 | 0x2000 },
                new Column { Name = "Number", Type = TypeValid | 2 | 0x2000 },
                new Column { Name = "Name", Type = TypeValid | TypeString | 64 },
                new Column { Name = "Type", Type = TypeValid | 2 },
            };
            _columns["_Tables"] = tableNames;
            _columns["_Columns"] = columnColumns;

            _tables.AddRange(ReadRows("_Tables").Select(row => (string)row[0]));
            foreach (var table in ReadRows("_Columns").GroupBy(row => (string)row[0]))
            {
                _columns[table.Key] = table.OrderBy(row => (int)row[1])
                    // The type is a bit field, so keep the 16 bits rather than the signed number.
                    .Select(row => new Column { Name = (string)row[2], Type = (int)row[3] & 0xffff })
                    .ToList();
            }
        }

        private int Width(Column column)
        {
            if (column.IsBinary)
                return 2;
            if (column.IsString)
                return _stringRefSize;
            return (column.Type & TypeSizeMask) == 4 ? 4 : 2;
        }

        private List<object[]> ReadRows(string table)
        {
            var columns = _columns[table];
            var rows = new List<object[]>();
            if (!_tableStreams.TryGetValue(table, out var data))
                return rows;

            var count = data.Length / columns.Sum(Width);
            for (var r = 0; r < count; r++)
                rows.Add(new object[columns.Count]);

            var offset = 0;
            for (var c = 0; c < columns.Count; c++)
            {
                var width = Width(columns[c]);
                for (var r = 0; r < count; r++, offset += width)
                {
                    uint raw = 0;
                    for (var b = 0; b < width; b++)
                        raw |= (uint)data[offset + b] << (8 * b);

                    if (columns[c].IsString)
                        rows[r][c] = _strings[raw];
                    else if (columns[c].IsBinary)
                        rows[r][c] = raw;
                    else if (raw == 0)
                        rows[r][c] = int.MinValue; // MSI_NULL_INTEGER
                    else
                        rows[r][c] = width == 4 ? (int)(raw ^ 0x80000000) : (int)raw - 0x8000;
                }
            }

            // A binary cell's content is a stream named after the table and the row's key.
            for (var c = 0; c < columns.Count; c++)
            {
                if (!columns[c].IsBinary)
                    continue;
                foreach (var row in rows)
                {
                    var key = columns.Select((column, i) => (column, i)).Where(x => x.column.IsKey)
                        .Select(x => Convert.ToString(row[x.i], CultureInfo.InvariantCulture));
                    var name = table + "." + string.Join(".", key);
                    row[c] = (uint)row[c] != 0 && _otherStreams.TryGetValue(name, out var bytes) ? bytes : Array.Empty<byte>();
                }
            }
            return rows;
        }

        public bool TableExists(string tableName) => _tables.Contains(tableName);

        public View OpenExecuteView(string query)
        {
            var match = Select.Match(query);
            if (!match.Success)
                throw new NotSupportedException("Unsupported MSI query: " + query);
            var table = match.Groups["table"].Value;

            if (table == "_Streams")
            {
                var streams = _otherStreams.AsEnumerable();
                if (match.Groups["name"].Success)
                    streams = streams.Where(s => s.Key == match.Groups["name"].Value);
                return new View(new[] { "Name", "Data" }, new[] { "s62", "V0" },
                    streams.Select(s => new object[] { s.Key, s.Value }).ToList());
            }

            if (match.Groups["name"].Success)
                throw new NotSupportedException("WHERE is only supported on _Streams: " + query);
            if (!_columns.TryGetValue(table, out var columns))
                throw new InvalidDataException($"The table '{table}' does not exist.");
            return new View(columns.Select(c => c.Name).ToArray(), columns.Select(c => c.TypeId).ToArray(), ReadRows(table));
        }

        public void Close()
        {
        }

        public void Dispose()
        {
        }
    }

    public sealed class View : IDisposable
    {
        private readonly string[] _names;
        private readonly string[] _types;
        private readonly List<object[]> _rows;
        private int _next;

        internal View(string[] names, string[] types, List<object[]> rows)
        {
            _names = names;
            _types = types;
            _rows = rows;
        }

        public bool Fetch(out Record record)
        {
            record = _next < _rows.Count ? new Record(_rows[_next++]) : null;
            return record != null;
        }

        /// <param name="columnInfo">0 for the column names, 1 for their types.</param>
        public void GetColumnInfo(int columnInfo, out Record record)
        {
            record = new Record((columnInfo == 0 ? _names : _types).Cast<object>().ToArray());
        }

        public void Close()
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>One row. Like msi.dll, fields are numbered from 1.</summary>
    public sealed class Record : IDisposable
    {
        private readonly object[] _values;
        private readonly int[] _read;

        internal Record(object[] values)
        {
            _values = values;
            _read = new int[values.Length];
        }

        public string this[int field] => GetString(field);

        public int GetFieldCount() => _values.Length;

        public string GetString(int field)
        {
            var value = _values[field - 1];
            if (value is int number && number == int.MinValue)
                return "";
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public int GetInteger(int field) => _values[field - 1] is int number ? number : int.MinValue;

        /// <summary>Reads the next part of a binary field. Returns 0 at the end.</summary>
        public int GetStream(int field, byte[] buffer, int length)
        {
            var data = (byte[])_values[field - 1];
            var count = Math.Min(length, data.Length - _read[field - 1]);
            Array.Copy(data, _read[field - 1], buffer, 0, count);
            _read[field - 1] += count;
            return count;
        }

        public void Dispose()
        {
        }
    }
}
