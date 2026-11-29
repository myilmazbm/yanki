using System.Data;

namespace Yanki.IntegrationTests.Benchmarks;

/// <summary>
/// A forward-only <see cref="IDataReader"/> over a row producer, so <c>SqlBulkCopy</c> can stream
/// tens of millions of generated rows without materialising them. Only the members SqlBulkCopy
/// uses with ordinal column mappings are implemented.
/// </summary>
internal sealed class RowReader(int fieldCount, Func<object[], bool> next) : IDataReader
{
    private readonly object[] _values = new object[fieldCount];

    public long RowsRead { get; private set; }

    public int FieldCount => fieldCount;

    public int Depth => 0;

    public bool IsClosed { get; private set; }

    public int RecordsAffected => -1;

    public object this[int i] => _values[i];

    public object this[string name] => throw new NotSupportedException();

    public bool Read()
    {
        if (IsClosed || !next(_values))
        {
            return false;
        }

        RowsRead++;
        return true;
    }

    public object GetValue(int i) => _values[i];

    public bool IsDBNull(int i) => _values[i] is DBNull;

    public int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var n = Math.Min(values.Length, fieldCount);
        Array.Copy(_values, values, n);
        return n;
    }

    public void Close() => IsClosed = true;

    public void Dispose() => Close();

    public bool NextResult() => false;

    public DataTable? GetSchemaTable() => null;

    public string GetName(int i) => "c" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public int GetOrdinal(string name) => throw new NotSupportedException();

    public string GetDataTypeName(int i) => throw new NotSupportedException();

    public Type GetFieldType(int i) => _values[i]?.GetType() ?? typeof(object);

    public bool GetBoolean(int i) => (bool)_values[i];

    public byte GetByte(int i) => (byte)_values[i];

    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();

    public char GetChar(int i) => throw new NotSupportedException();

    public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) => throw new NotSupportedException();

    public IDataReader GetData(int i) => throw new NotSupportedException();

    public DateTime GetDateTime(int i) => (DateTime)_values[i];

    public decimal GetDecimal(int i) => throw new NotSupportedException();

    public double GetDouble(int i) => throw new NotSupportedException();

    public float GetFloat(int i) => throw new NotSupportedException();

    public Guid GetGuid(int i) => (Guid)_values[i];

    public short GetInt16(int i) => throw new NotSupportedException();

    public int GetInt32(int i) => (int)_values[i];

    public long GetInt64(int i) => (long)_values[i];

    public string GetString(int i) => (string)_values[i];
}
