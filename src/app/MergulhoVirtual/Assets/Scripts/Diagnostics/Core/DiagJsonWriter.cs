using System;
using System.Globalization;
using System.Text;

/// <summary>
/// One value of a <see cref="Diag.Event(string)"/> key→value pair. A small
/// struct with implicit conversions, so call sites pass a string, a number or a
/// bool directly and nothing is boxed and no params array is allocated.
/// </summary>
public readonly struct DiagValue
{
    internal enum ValueKind : byte { None, Str, Num, Int, Bool }

    internal readonly ValueKind Kind;
    internal readonly string Str;
    internal readonly double Num;
    internal readonly long Int;

    DiagValue(ValueKind kind, string s, double d, long l)
    {
        Kind = kind;
        Str = s;
        Num = d;
        Int = l;
    }

    public static implicit operator DiagValue(string v) => new DiagValue(ValueKind.Str, v ?? "", 0, 0);
    public static implicit operator DiagValue(float v) => new DiagValue(ValueKind.Num, null, v, 0);
    public static implicit operator DiagValue(double v) => new DiagValue(ValueKind.Num, null, v, 0);
    public static implicit operator DiagValue(int v) => new DiagValue(ValueKind.Int, null, 0, v);
    public static implicit operator DiagValue(long v) => new DiagValue(ValueKind.Int, null, 0, v);
    public static implicit operator DiagValue(bool v) => new DiagValue(ValueKind.Bool, null, 0, v ? 1 : 0);
}

/// <summary>
/// Writes JSON Lines by hand into a <see cref="StringBuilder"/>: one object per
/// line, no allocation beyond what the builder itself needs.
///
/// <para><b>Nothing here may format a number through the current culture.</b>
/// The testers' phones are pt-BR, where <c>1.5f.ToString()</c> is <c>"1,5"</c> —
/// one stray comma and every line after it is unparseable. So digits are
/// appended one at a time (<see cref="AppendFixed"/>, <see cref="AppendLong"/>);
/// <c>StringBuilder.Append(float)</c> and friends are never called.</para>
///
/// <para>Strings are escaped for JSON <em>and</em> for line-oriented readers:
/// besides quotes, backslashes and C0 controls, the three characters Python's
/// <c>str.splitlines()</c> treats as line breaks (U+0085, U+2028, U+2029) are
/// written as <c>\uXXXX</c>, so a log message can never split a line.</para>
///
/// Not thread-safe: the owner (<see cref="DiagSession"/>) serialises access.
/// </summary>
internal sealed class DiagJsonWriter
{
    /// <summary>Decimals used for a <see cref="DiagValue"/> number.</summary>
    public const int DefaultDecimals = 4;

    static readonly double[] Pow10 = { 1, 10, 100, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9 };

    /// <summary>The builder lines are appended to. Swapped by the owner when it
    /// hands a full buffer to the IO side.</summary>
    public StringBuilder Buffer;

    public DiagJsonWriter(StringBuilder buffer)
    {
        Buffer = buffer;
    }

    /// <summary>Opens a line: <c>{"t":12.345,"k":"ev"</c>.</summary>
    public void BeginLine(double t, string kind)
    {
        Buffer.Append("{\"t\":");
        AppendFixed(Buffer, t, 3);
        Buffer.Append(",\"k\":\"");
        AppendEscaped(Buffer, kind, int.MaxValue);
        Buffer.Append('"');
    }

    /// <summary>Closes the line with <c>}</c> and a single <c>\n</c>.</summary>
    public void EndLine()
    {
        Buffer.Append("}\n");
    }

    void Key(string key)
    {
        Buffer.Append(",\"");
        AppendEscaped(Buffer, key, int.MaxValue);
        Buffer.Append("\":");
    }

    /// <summary>A string member. Null is written as <c>""</c>. A value longer
    /// than <paramref name="maxChars"/> is cut there and ends in "…".</summary>
    public void Str(string key, string value, int maxChars = int.MaxValue)
    {
        Key(key);
        Buffer.Append('"');
        AppendEscaped(Buffer, value, maxChars);
        Buffer.Append('"');
    }

    /// <summary>A fixed-decimal number. NaN and ±Infinity are written as <c>null</c>.</summary>
    public void Num(string key, double value, int decimals)
    {
        Key(key);
        AppendFixed(Buffer, value, decimals);
    }

    public void Int(string key, long value)
    {
        Key(key);
        AppendLong(Buffer, value);
    }

    public void Bool(string key, bool value)
    {
        Key(key);
        Buffer.Append(value ? "true" : "false");
    }

    /// <summary>A three-element array: <c>"p":[x,y,z]</c>.</summary>
    public void Vec3(string key, double x, double y, double z, int decimals)
    {
        Key(key);
        Buffer.Append('[');
        AppendFixed(Buffer, x, decimals);
        Buffer.Append(',');
        AppendFixed(Buffer, y, decimals);
        Buffer.Append(',');
        AppendFixed(Buffer, z, decimals);
        Buffer.Append(']');
    }

    /// <summary>A four-element array in x,y,z,w order: <c>"q":[x,y,z,w]</c>.</summary>
    public void Quat(string key, double x, double y, double z, double w, int decimals)
    {
        Key(key);
        Buffer.Append('[');
        AppendFixed(Buffer, x, decimals);
        Buffer.Append(',');
        AppendFixed(Buffer, y, decimals);
        Buffer.Append(',');
        AppendFixed(Buffer, z, decimals);
        Buffer.Append(',');
        AppendFixed(Buffer, w, decimals);
        Buffer.Append(']');
    }

    /// <summary>One <see cref="Diag.Event(string)"/> pair. A null key or an
    /// unset value writes nothing.</summary>
    public void Value(string key, in DiagValue value, int maxChars = int.MaxValue)
    {
        if (key == null) return;
        switch (value.Kind)
        {
            case DiagValue.ValueKind.Str: Str(key, value.Str, maxChars); break;
            case DiagValue.ValueKind.Num: Num(key, value.Num, DefaultDecimals); break;
            case DiagValue.ValueKind.Int: Int(key, value.Int); break;
            case DiagValue.ValueKind.Bool: Bool(key, value.Int != 0); break;
        }
    }

    // ------------------------------------------------------------ primitives

    /// <summary>
    /// Appends <paramref name="value"/> escaped for a JSON string (without the
    /// surrounding quotes), stopping after <paramref name="maxChars"/> source
    /// characters. A cut never lands between the two halves of a surrogate pair.
    /// </summary>
    internal static void AppendEscaped(StringBuilder sb, string value, int maxChars)
    {
        if (string.IsNullOrEmpty(value)) return;

        int length = value.Length;
        bool truncated = false;
        if (length > maxChars)
        {
            length = Math.Max(0, maxChars);
            if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
            truncated = true;
        }

        for (int i = 0; i < length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == '\u0085' || c == '\u2028' || c == '\u2029' || c == '\u007f')
                        AppendUnicodeEscape(sb, c);
                    else
                        sb.Append(c);
                    break;
            }
        }

        if (truncated) sb.Append('…');
    }

    static void AppendUnicodeEscape(StringBuilder sb, char c)
    {
        const string hex = "0123456789abcdef";
        sb.Append("\\u");
        sb.Append(hex[(c >> 12) & 0xF]);
        sb.Append(hex[(c >> 8) & 0xF]);
        sb.Append(hex[(c >> 4) & 0xF]);
        sb.Append(hex[c & 0xF]);
    }

    /// <summary>
    /// Appends <paramref name="value"/> with exactly <paramref name="decimals"/>
    /// fraction digits and a '.' separator, whatever the current culture is.
    /// NaN/Infinity become <c>null</c> (JSON has no spelling for them).
    /// </summary>
    internal static void AppendFixed(StringBuilder sb, double value, int decimals)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            sb.Append("null");
            return;
        }

        if (decimals < 0) decimals = 0;
        if (decimals >= Pow10.Length) decimals = Pow10.Length - 1;

        bool negative = value < 0;
        if (negative) value = -value;

        double scale = Pow10[decimals];
        double scaled = Math.Round(value * scale, MidpointRounding.AwayFromZero);
        if (scaled >= 9.0e18)
        {
            // Out of long range: rare enough (nothing recorded here is that big)
            // that one allocation is fine. "R" + invariant keeps it valid JSON.
            if (negative) sb.Append('-');
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
            return;
        }

        ulong n = (ulong)scaled;
        ulong unit = (ulong)scale;
        ulong whole = n / unit;
        ulong fraction = n % unit;

        if (negative && n != 0) sb.Append('-');
        AppendULong(sb, whole);
        if (decimals == 0) return;

        sb.Append('.');
        // Left-pad the fraction with zeros to `decimals` digits.
        for (ulong pad = unit / 10; pad > 1 && fraction < pad; pad /= 10) sb.Append('0');
        AppendULong(sb, fraction);
    }

    /// <summary>Appends an integer in invariant form, no allocation.</summary>
    internal static void AppendLong(StringBuilder sb, long value)
    {
        if (value < 0)
        {
            sb.Append('-');
            // Negating long.MinValue overflows; going through ulong does not.
            AppendULong(sb, (ulong)(-(value + 1)) + 1UL);
        }
        else
        {
            AppendULong(sb, (ulong)value);
        }
    }

    static void AppendULong(StringBuilder sb, ulong value)
    {
        if (value >= 10) AppendULong(sb, value / 10);
        sb.Append((char)('0' + (int)(value % 10)));
    }
}
