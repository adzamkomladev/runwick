using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Runwick.Serialization;

/// <summary>
/// The typed value model of the canonical hashing encoding (tags 0–6). It is distinct from the
/// JSON storage format and is used only to compute fingerprints.
/// </summary>
internal abstract record CanonicalValue
{
    public static readonly CanonicalValue Null = new CanonicalNull();
    public static readonly CanonicalValue True = new CanonicalBool(true);
    public static readonly CanonicalValue False = new CanonicalBool(false);

    public static CanonicalValue Str(string value) => new CanonicalString(value);

    public static CanonicalValue Bool(bool value) => value ? True : False;

    /// <summary>Schema-generated integer: invariant base-10, no leading zeroes or plus sign.</summary>
    public static CanonicalValue Int(long value) => new CanonicalNumber(value.ToString(CultureInfo.InvariantCulture));

    public static CanonicalValue Number(string lexeme) => new CanonicalNumber(lexeme);

    public static CanonicalValue Array(params IEnumerable<CanonicalValue> items) => new CanonicalArray([.. items]);

    public static CanonicalObjectBuilder Object() => new();

    public static CanonicalValue OrNull(string? value) => value is null ? Null : Str(value);
}

internal sealed record CanonicalNull : CanonicalValue;

internal sealed record CanonicalBool(bool Value) : CanonicalValue;

internal sealed record CanonicalString(string Value) : CanonicalValue;

internal sealed record CanonicalNumber(string Lexeme) : CanonicalValue;

internal sealed record CanonicalArray(IReadOnlyList<CanonicalValue> Items) : CanonicalValue;

internal sealed record CanonicalObject(IReadOnlyList<KeyValuePair<string, CanonicalValue>> Properties) : CanonicalValue;

/// <summary>A value already encoded by <see cref="CanonicalEncoder.Encode"/>, written verbatim (a value hashed alone and
/// inside a larger envelope is encoded once).</summary>
internal sealed record CanonicalEncoded(ReadOnlyMemory<byte> Bytes) : CanonicalValue;

internal sealed class CanonicalObjectBuilder
{
    readonly List<KeyValuePair<string, CanonicalValue>> _properties = [];

    public CanonicalObjectBuilder Add(string name, CanonicalValue value)
    {
        _properties.Add(new(name, value));
        return this;
    }

    public CanonicalObjectBuilder Add(string name, string? value) => Add(name, CanonicalValue.OrNull(value));

    public CanonicalObjectBuilder Add(string name, long value) => Add(name, CanonicalValue.Int(value));

    public CanonicalObjectBuilder Add(string name, bool value) => Add(name, CanonicalValue.Bool(value));

    public CanonicalValue Build() => new CanonicalObject([.. _properties]);
}

internal sealed class CanonicalEncodingException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Encodes <see cref="CanonicalValue"/> trees and hashes them as
/// <c>SHA-256(UTF8(domain) || 0x00 || Encode(value))</c>.
/// </summary>
internal static class CanonicalEncoder
{
    public const string DispatchRequestDomain = "runwick.dispatch-request.v1";
    public const string CommandDomain = "runwick.command.v1";

    const byte TagNull = 0, TagFalse = 1, TagTrue = 2, TagString = 3, TagNumber = 4, TagArray = 5, TagObject = 6;

    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] Encode(CanonicalValue value)
    {
        using var sink = new Sink(hashing: false);
        Write(sink, value);
        return sink.ToArray();
    }

    /// <summary>SHA-256 over the domain, a zero byte and the encoding; a large value (a dispatch body may hold megabytes of
    /// encoded payload) is hashed in chunks instead of being buffered whole.</summary>
    public static byte[] Digest(string domain, CanonicalValue value)
    {
        using var sink = new Sink(hashing: true);
        var span = sink.GetSpan(domain.Length);
        sink.Advance(Encoding.ASCII.GetBytes(domain, span));
        sink.WriteByte(0);
        Write(sink, value);
        return sink.Hash();
    }

    static void Write(Sink output, CanonicalValue value)
    {
        switch (value)
        {
            case CanonicalEncoded e:
                output.Write(e.Bytes.Span);
                break;
            case CanonicalNull:
                output.WriteByte(TagNull);
                break;
            case CanonicalBool b:
                output.WriteByte(b.Value ? TagTrue : TagFalse);
                break;
            case CanonicalString s:
                output.WriteByte(TagString);
                WriteString(output, s.Value);
                break;
            case CanonicalNumber n:
                ValidateNumber(n.Lexeme);
                output.WriteByte(TagNumber);
                WriteUInt32(output, (uint)n.Lexeme.Length);
                output.Advance(Encoding.ASCII.GetBytes(n.Lexeme, output.GetSpan(n.Lexeme.Length)));
                break;
            case CanonicalArray a:
                output.WriteByte(TagArray);
                WriteUInt32(output, (uint)a.Items.Count);
                foreach (var item in a.Items)
                {
                    Write(output, item);
                }

                break;
            case CanonicalObject o:
                output.WriteByte(TagObject);
                WriteObject(output, o.Properties);
                break;
            default:
                throw new InvalidOperationException($"Unknown canonical value {value.GetType().Name}.");
        }
    }

    static void WriteObject(Sink output, IReadOnlyList<KeyValuePair<string, CanonicalValue>> properties)
    {
        var count = properties.Count;
        var sorted = ArrayPool<KeyValuePair<string, CanonicalValue>>.Shared.Rent(count);
        try
        {
            // Every name is checked before the duplicate check, so an invalid name reports invalid UTF-8 first.
            for (var i = 0; i < count; i++)
            {
                Utf8Length(properties[i].Key);
                sorted[i] = properties[i];
            }

            Array.Sort(sorted, 0, count, NameOrder.Instance);
            for (var i = 1; i < count; i++)
            {
                if (string.Equals(sorted[i - 1].Key, sorted[i].Key, StringComparison.Ordinal))
                {
                    throw new CanonicalEncodingException(RunwickErrorCodes.PayloadDuplicateProperty, "Duplicate decoded property name.");
                }
            }

            WriteUInt32(output, (uint)count);
            for (var i = 0; i < count; i++)
            {
                output.WriteByte(TagString);
                WriteString(output, sorted[i].Key);
                Write(output, sorted[i].Value);
            }
        }
        finally
        {
            ArrayPool<KeyValuePair<string, CanonicalValue>>.Shared.Return(sorted, clearArray: true);
        }
    }

    static int Utf8Length(string value)
    {
        try
        {
            return StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            throw new CanonicalEncodingException(RunwickErrorCodes.PayloadInvalidUtf8, "String contains an unpaired surrogate.");
        }
    }

    static void WriteString(Sink output, string value)
    {
        var count = Utf8Length(value);
        WriteUInt32(output, (uint)count);
        output.Advance(StrictUtf8.GetBytes(value, output.GetSpan(count)));
    }

    static void WriteUInt32(Sink output, uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(output.GetSpan(4), value);
        output.Advance(4);
    }

    /// <summary>Validates an RFC 8259 number lexeme (no NaN/Infinity, no leading plus or zeroes).</summary>
    public static void ValidateNumber(string lexeme)
    {
        if (lexeme.Length == 0)
        {
            Invalid();
        }

        var i = 0;
        if (lexeme[i] == '-')
        {
            i++;
        }

        if (i >= lexeme.Length)
        {
            Invalid();
        }

        if (lexeme[i] == '0')
        {
            i++;
        }
        else if (lexeme[i] is >= '1' and <= '9')
        {
            while (i < lexeme.Length && char.IsAsciiDigit(lexeme[i]))
            {
                i++;
            }
        }
        else
        {
            Invalid();
        }

        if (i < lexeme.Length && lexeme[i] == '.')
        {
            i++;
            var start = i;
            while (i < lexeme.Length && char.IsAsciiDigit(lexeme[i]))
            {
                i++;
            }

            if (i == start)
            {
                Invalid();
            }
        }

        if (i < lexeme.Length && lexeme[i] is 'e' or 'E')
        {
            i++;
            if (i < lexeme.Length && lexeme[i] is '+' or '-')
            {
                i++;
            }

            var start = i;
            while (i < lexeme.Length && char.IsAsciiDigit(lexeme[i]))
            {
                i++;
            }

            if (i == start)
            {
                Invalid();
            }
        }

        if (i != lexeme.Length)
        {
            Invalid();
        }

        // Grammar first, then length — the same order as the scanner and the Node encoder.
        if (lexeme.Length > PayloadBounds.MaxNumberLexemeBytes)
        {
            throw new CanonicalEncodingException(RunwickErrorCodes.PayloadNumberTooLong, "Number lexeme is too long.");
        }

        static void Invalid() => throw new CanonicalEncodingException(RunwickErrorCodes.PayloadInvalidNumber, "Not a JSON number lexeme.");
    }

    /// <summary>Bytewise order of the strict UTF-8 encodings of two valid UTF-16 strings, without encoding them: at the first
    /// differing unit, surrogates (code points above U+FFFF) sort after U+E000–U+FFFF.</summary>
    sealed class NameOrder : IComparer<KeyValuePair<string, CanonicalValue>>
    {
        public static readonly NameOrder Instance = new();

        public int Compare(KeyValuePair<string, CanonicalValue> x, KeyValuePair<string, CanonicalValue> y)
        {
            var a = x.Key;
            var b = y.Key;
            var i = a.AsSpan().CommonPrefixLength(b);
            return i == a.Length || i == b.Length ? a.Length - b.Length : Rank(a[i]) - Rank(b[i]);

            static int Rank(char c) => c < 0xD800 ? c : c >= 0xE000 ? c - 0x800 : c + 0x2000;
        }
    }

    /// <summary>The output of one encoding: a pooled buffer that grows (<see cref="Encode"/>) or, once full, is fed to
    /// SHA-256 and reused (<see cref="Digest"/>). A value that fits the buffer is hashed in one call.</summary>
    sealed class Sink(bool hashing) : IDisposable
    {
        byte[] _buffer = ArrayPool<byte>.Shared.Rent(4096);
        int _length;
        IncrementalHash? _hash;

        public Span<byte> GetSpan(int size)
        {
            if (_buffer.Length - _length < size)
            {
                if (hashing)
                {
                    Flush();
                }

                if (_buffer.Length - _length < size)
                {
                    var next = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _length + size));
                    _buffer.AsSpan(0, _length).CopyTo(next);
                    ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
                    _buffer = next;
                }
            }

            return _buffer.AsSpan(_length, size);
        }

        public void Advance(int count) => _length += count;

        public void WriteByte(byte value)
        {
            GetSpan(1)[0] = value;
            _length++;
        }

        public void Write(ReadOnlySpan<byte> bytes)
        {
            if (hashing && bytes.Length > _buffer.Length)
            {
                Flush();
                _hash!.AppendData(bytes);
                return;
            }

            bytes.CopyTo(GetSpan(bytes.Length));
            _length += bytes.Length;
        }

        void Flush()
        {
            (_hash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).AppendData(_buffer, 0, _length);
            _length = 0;
        }

        public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

        public byte[] Hash()
        {
            if (_hash is null)
            {
                return SHA256.HashData(_buffer.AsSpan(0, _length));
            }

            Flush();
            return _hash.GetHashAndReset();
        }

        public void Dispose()
        {
            ArrayPool<byte>.Shared.Return(_buffer, clearArray: true);
            _hash?.Dispose();
        }
    }
}
