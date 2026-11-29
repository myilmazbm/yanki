using System.Collections;
using System.Data.Common;

namespace Yanki.Seed;

/// <summary>
/// A forward-only reader over generated rows for <see cref="Microsoft.Data.SqlClient.SqlBulkCopy"/>: rows are
/// produced on demand by <c>fill</c>, so a batch of any size streams without being materialised.
/// </summary>
internal sealed class RowSource(string[] columns, Type[] types, Func<object?[], bool> fill) : DbDataReader
{
    private readonly object?[] _row = new object?[columns.Length];
    private bool _closed;

    public long RowsRead { get; private set; }

    public override int FieldCount => columns.Length;

    public override bool HasRows => true;

    public override bool IsClosed => _closed;

    public override int RecordsAffected => -1;

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override bool Read()
    {
        Array.Clear(_row);
        if (_closed || !fill(_row))
        {
            return false;
        }

        RowsRead++;
        return true;
    }

    public override object GetValue(int ordinal) => _row[ordinal] ?? DBNull.Value;

    public override bool IsDBNull(int ordinal) => _row[ordinal] is null;

    public override string GetName(int ordinal) => columns[ordinal];

    public override int GetOrdinal(string name) => Array.IndexOf(columns, name);

    public override Type GetFieldType(int ordinal) => types[ordinal];

    public override string GetDataTypeName(int ordinal) => types[ordinal].Name;

    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int n = Math.Min(values.Length, _row.Length);
        for (int i = 0; i < n; i++)
        {
            values[i] = GetValue(i);
        }

        return n;
    }

    public override bool NextResult() => false;

    public override void Close() => _closed = true;

    public override IEnumerator GetEnumerator() => throw new NotSupportedException();

    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);

    public override byte GetByte(int ordinal) => (byte)GetValue(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        byte[] value = (byte[])GetValue(ordinal);
        if (buffer is null)
        {
            return value.Length;
        }

        int count = (int)Math.Min(length, value.Length - dataOffset);
        Array.Copy(value, dataOffset, buffer, bufferOffset, count);
        return count;
    }

    public override char GetChar(int ordinal) => (char)GetValue(ordinal);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        string value = (string)GetValue(ordinal);
        if (buffer is null)
        {
            return value.Length;
        }

        int count = (int)Math.Min(length, value.Length - dataOffset);
        value.CopyTo((int)dataOffset, buffer, bufferOffset, count);
        return count;
    }

    public override DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);

    public override decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);

    public override double GetDouble(int ordinal) => (double)GetValue(ordinal);

    public override float GetFloat(int ordinal) => (float)GetValue(ordinal);

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override short GetInt16(int ordinal) => (short)GetValue(ordinal);

    public override int GetInt32(int ordinal) => (int)GetValue(ordinal);

    public override long GetInt64(int ordinal) => (long)GetValue(ordinal);

    public override string GetString(int ordinal) => (string)GetValue(ordinal);
}
