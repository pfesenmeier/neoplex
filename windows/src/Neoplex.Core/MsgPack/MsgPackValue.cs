using System.Globalization;
using System.Text;

namespace Neoplex.Core.MsgPack;

public enum MsgPackKind : byte { Nil, Bool, Int, UInt, Float, String, Binary, Array, Map, Ext }

/// <summary>
/// One msgpack value. Port of the Mac app's <c>MsgPackValue</c>.
/// </summary>
/// <remarks>
/// Maps keep their pairs in wire order, because msgpack allows any key type
/// and nvim's redraw maps are small enough that a linear lookup is fine.
/// Immutable; the arrays it holds must not be changed after construction.
/// </remarks>
public sealed class MsgPackValue : IEquatable<MsgPackValue>
{
    public MsgPackKind Kind { get; }
    private readonly ulong _bits;      // bool, int (as two's complement), uint, float bits
    private readonly object? _ref;     // string, byte[], MsgPackValue[], KeyValuePair[]
    public sbyte ExtType { get; }

    private MsgPackValue(MsgPackKind kind, ulong bits = 0, object? reference = null, sbyte extType = 0)
    {
        Kind = kind;
        _bits = bits;
        _ref = reference;
        ExtType = extType;
    }

    public static readonly MsgPackValue Nil = new(MsgPackKind.Nil);
    public static readonly MsgPackValue True = new(MsgPackKind.Bool, 1);
    public static readonly MsgPackValue False = new(MsgPackKind.Bool, 0);
    public static readonly MsgPackValue EmptyArray = new(MsgPackKind.Array, 0, System.Array.Empty<MsgPackValue>());
    public static readonly MsgPackValue EmptyMap = new(MsgPackKind.Map, 0, System.Array.Empty<KeyValuePair<MsgPackValue, MsgPackValue>>());

    // Shared instances for the values redraw is mostly made of: small numbers (highlight
    // ids, repeat counts, rows) and one-character cells. Safe to share because values are
    // immutable and equality never depends on identity.
    private const int SmallIntMin = -32;
    private const int SmallIntMax = 255;
    private static readonly MsgPackValue[] SmallInts = BuildSmallInts(MsgPackKind.Int, SmallIntMin);
    private static readonly MsgPackValue[] SmallUInts = BuildSmallInts(MsgPackKind.UInt, 0);
    private static readonly MsgPackValue[] AsciiChars = BuildAsciiChars();
    internal static readonly MsgPackValue EmptyString = new(MsgPackKind.String, 0, "");

    private static MsgPackValue[] BuildSmallInts(MsgPackKind kind, int min)
    {
        var table = new MsgPackValue[SmallIntMax - min + 1];
        for (int i = 0; i < table.Length; i++) table[i] = new(kind, unchecked((ulong)(long)(i + min)));
        return table;
    }

    private static MsgPackValue[] BuildAsciiChars()
    {
        var table = new MsgPackValue[0x7F - 0x20];
        for (int i = 0; i < table.Length; i++) table[i] = new(MsgPackKind.String, 0, ((char)(i + 0x20)).ToString());
        return table;
    }

    /// <summary>The shared one-character string for a printable ASCII byte (0x20 to 0x7E).</summary>
    internal static MsgPackValue AsciiChar(byte c) => AsciiChars[c - 0x20];

    public static MsgPackValue Bool(bool b) => b ? True : False;
    public static MsgPackValue Int(long i) =>
        i is >= SmallIntMin and <= SmallIntMax ? SmallInts[i - SmallIntMin] : new(MsgPackKind.Int, unchecked((ulong)i));
    public static MsgPackValue UInt(ulong u) => u <= SmallIntMax ? SmallUInts[u] : new(MsgPackKind.UInt, u);
    public static MsgPackValue Float(double d) => new(MsgPackKind.Float, unchecked((ulong)BitConverter.DoubleToInt64Bits(d)));
    public static MsgPackValue String(string s) => new(MsgPackKind.String, 0, s);
    public static MsgPackValue Binary(byte[] b) => new(MsgPackKind.Binary, 0, b);
    public static MsgPackValue Array(params MsgPackValue[] items) => new(MsgPackKind.Array, 0, items);
    public static MsgPackValue Array(IEnumerable<MsgPackValue> items) => new(MsgPackKind.Array, 0, items.ToArray());
    public static MsgPackValue Map(params KeyValuePair<MsgPackValue, MsgPackValue>[] pairs) => new(MsgPackKind.Map, 0, pairs);
    public static MsgPackValue Map(params ReadOnlySpan<(string Key, MsgPackValue Value)> pairs)
    {
        var result = new KeyValuePair<MsgPackValue, MsgPackValue>[pairs.Length];
        for (int i = 0; i < pairs.Length; i++)
            result[i] = new(String(pairs[i].Key), pairs[i].Value);
        return new(MsgPackKind.Map, 0, result);
    }
    public static MsgPackValue Ext(sbyte type, byte[] data) => new(MsgPackKind.Ext, 0, data, type);

    public static implicit operator MsgPackValue(string s) => String(s);
    public static implicit operator MsgPackValue(long i) => Int(i);
    public static implicit operator MsgPackValue(int i) => Int(i);
    public static implicit operator MsgPackValue(bool b) => Bool(b);
    public static implicit operator MsgPackValue(double d) => Float(d);

    // MARK: Accessors

    public bool IsNil => Kind == MsgPackKind.Nil;

    public bool? BoolValue => Kind == MsgPackKind.Bool ? _bits != 0 : null;

    /// <summary>Any integer that fits in a long. nvim sends small positive numbers as uint.</summary>
    public long? Int64Value => Kind switch
    {
        MsgPackKind.Int => unchecked((long)_bits),
        MsgPackKind.UInt when _bits <= long.MaxValue => (long)_bits,
        _ => null,
    };

    /// <summary>Any integer that fits in an int.</summary>
    public int? IntValue => Int64Value is long l && l >= int.MinValue && l <= int.MaxValue ? (int)l : null;

    public ulong? UInt64Value => Kind switch
    {
        MsgPackKind.UInt => _bits,
        MsgPackKind.Int when unchecked((long)_bits) >= 0 => _bits,
        _ => null,
    };

    public double? DoubleValue => Kind switch
    {
        MsgPackKind.Float => BitConverter.Int64BitsToDouble(unchecked((long)_bits)),
        MsgPackKind.Int => unchecked((long)_bits),
        MsgPackKind.UInt => _bits,
        _ => null,
    };

    /// <summary>Strings, and binary data read as UTF-8 (nvim sometimes sends bin for text).</summary>
    public string? StringValue => Kind switch
    {
        MsgPackKind.String => (string)_ref!,
        MsgPackKind.Binary => Encoding.UTF8.GetString((byte[])_ref!),
        _ => null,
    };

    public byte[]? BinaryValue => Kind is MsgPackKind.Binary or MsgPackKind.Ext ? (byte[])_ref! : null;

    public IReadOnlyList<MsgPackValue>? ArrayValue => Kind == MsgPackKind.Array ? (MsgPackValue[])_ref! : null;

    /// <summary>
    /// The items of an array as a span, for the decoders on the redraw path. A span
    /// indexes the array directly instead of going through <see cref="IReadOnlyList{T}"/>.
    /// </summary>
    public bool TryGetArray(out ReadOnlySpan<MsgPackValue> items)
    {
        if (Kind != MsgPackKind.Array)
        {
            items = default;
            return false;
        }
        items = (MsgPackValue[])_ref!;
        return true;
    }

    /// <summary>The array itself, without copying. Callers must not change it.</summary>
    internal MsgPackValue[]? ArrayItems => Kind == MsgPackKind.Array ? (MsgPackValue[])_ref! : null;

    public IReadOnlyList<KeyValuePair<MsgPackValue, MsgPackValue>>? MapValue =>
        Kind == MsgPackKind.Map ? (KeyValuePair<MsgPackValue, MsgPackValue>[])_ref! : null;

    /// <summary>Looks up a string key in a map. Null for non-maps and missing keys.</summary>
    public MsgPackValue? this[string key]
    {
        get
        {
            if (Kind != MsgPackKind.Map) return null;
            foreach (var (k, v) in (KeyValuePair<MsgPackValue, MsgPackValue>[])_ref!)
                if (k.StringValue == key) return v;
            return null;
        }
    }

    /// <summary>Array element, or null when out of range or not an array.</summary>
    public MsgPackValue? this[int index]
    {
        get
        {
            if (Kind != MsgPackKind.Array) return null;
            var items = (MsgPackValue[])_ref!;
            return index >= 0 && index < items.Length ? items[index] : null;
        }
    }

    // MARK: Equality

    public bool Equals(MsgPackValue? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        // Signed and unsigned encodings of the same number count as equal.
        if (Kind is MsgPackKind.Int or MsgPackKind.UInt && other.Kind is MsgPackKind.Int or MsgPackKind.UInt)
        {
            if (Kind == other.Kind) return _bits == other._bits;
            var signed = Kind == MsgPackKind.Int ? this : other;
            var unsigned = Kind == MsgPackKind.Int ? other : this;
            return unchecked((long)signed._bits) >= 0 && signed._bits == unsigned._bits;
        }
        if (Kind != other.Kind) return false;
        switch (Kind)
        {
            case MsgPackKind.Nil: return true;
            case MsgPackKind.Bool: return _bits == other._bits;
            case MsgPackKind.Float:
                var a = DoubleValue!.Value;
                var b = other.DoubleValue!.Value;
                return a == b || (double.IsNaN(a) && double.IsNaN(b));
            case MsgPackKind.String: return (string)_ref! == (string)other._ref!;
            case MsgPackKind.Binary: return ((byte[])_ref!).AsSpan().SequenceEqual((byte[])other._ref!);
            case MsgPackKind.Ext: return ExtType == other.ExtType && ((byte[])_ref!).AsSpan().SequenceEqual((byte[])other._ref!);
            case MsgPackKind.Array:
                var x = (MsgPackValue[])_ref!;
                var y = (MsgPackValue[])other._ref!;
                if (x.Length != y.Length) return false;
                for (int i = 0; i < x.Length; i++) if (!x[i].Equals(y[i])) return false;
                return true;
            case MsgPackKind.Map:
                var m = (KeyValuePair<MsgPackValue, MsgPackValue>[])_ref!;
                var n = (KeyValuePair<MsgPackValue, MsgPackValue>[])other._ref!;
                if (m.Length != n.Length) return false;
                for (int i = 0; i < m.Length; i++)
                    if (!m[i].Key.Equals(n[i].Key) || !m[i].Value.Equals(n[i].Value)) return false;
                return true;
            default: return false;
        }
    }

    public override bool Equals(object? obj) => obj is MsgPackValue v && Equals(v);

    public override int GetHashCode() => Kind switch
    {
        MsgPackKind.String => ((string)_ref!).GetHashCode(),
        MsgPackKind.Int or MsgPackKind.UInt or MsgPackKind.Bool or MsgPackKind.Float => _bits.GetHashCode(),
        _ => (int)Kind,
    };

    public override string ToString() => Kind switch
    {
        MsgPackKind.Nil => "nil",
        MsgPackKind.Bool => _bits != 0 ? "true" : "false",
        MsgPackKind.Int => unchecked((long)_bits).ToString(CultureInfo.InvariantCulture),
        MsgPackKind.UInt => _bits.ToString(CultureInfo.InvariantCulture),
        MsgPackKind.Float => DoubleValue!.Value.ToString(CultureInfo.InvariantCulture),
        MsgPackKind.String => "\"" + (string)_ref! + "\"",
        MsgPackKind.Binary => $"bin({((byte[])_ref!).Length} bytes)",
        MsgPackKind.Array => "[" + string.Join(", ", ((MsgPackValue[])_ref!).Select(v => v.ToString())) + "]",
        MsgPackKind.Map => "{" + string.Join(", ", ((KeyValuePair<MsgPackValue, MsgPackValue>[])_ref!).Select(p => $"{p.Key}: {p.Value}")) + "}",
        MsgPackKind.Ext => NvimHandle.TryFrom(this, out var h) ? h.ToString() : $"ext({ExtType}, {((byte[])_ref!).Length} bytes)",
        _ => "?",
    };
}
