using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace YorteImpact.Services;

/// <summary>Editable text recovered from a PSD text layer (TySh block).</summary>
public sealed class PsdTextLayer
{
    public string Text { get; init; } = "";
    public string FontName { get; init; } = "";
    public double FontSize { get; init; }          // pixels
    public double LetterSpacing { get; init; }     // pixels
    public double LineSpacing { get; init; } = 120;// percent of the font size
    public int Justification { get; init; }        // 0 left, 1 right, 2 center
    public byte Red { get; init; }
    public byte Green { get; init; }
    public byte Blue { get; init; }
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public bool Underline { get; init; }
    public bool Strikethrough { get; init; }
    public bool? Rtl { get; init; }                // base writing direction, when the file states it
    public double Rotation { get; init; }          // degrees, clockwise
    public double WrapWidth { get; init; }         // 0 = no wrapping

    public bool HasLayout => Text.Length > 0 && FontSize > 0;
}

/// <summary>
/// Reads the text style from a PSD text layer. The transform sits at a fixed
/// offset; the content and styling live in the embedded text engine data.
/// </summary>
public static class PsdTextReader
{
    public static bool TryRead(byte[] block, out PsdTextLayer? text)
    {
        text = null;
        try
        {
            if (block.Length < 56) return false;
            if ((block[0] << 8 | block[1]) != 1) return false;

            double a = ReadDouble(block, 2);
            double b = ReadDouble(block, 10);
            double d = ReadDouble(block, 26);

            byte[]? engineBytes = FindEngineData(block);
            if (engineBytes == null) return false;

            var root = ParseEngineData(engineBytes);
            var engine = GetDictionary(root, "EngineDict");
            if (engine == null) return false;

            string content = GetString(GetDictionary(engine, "Editor"), "Text");
            if (content.Length == 0) return false;
            content = content.Replace("\r\n", "\n").Replace('\r', '\n')
                .TrimEnd('\0', '\u0003', '\n');
            if (content.Length == 0) return false;

            double scale = Math.Sqrt(a * a + b * b);
            if (scale is <= 0.001 or > 1000) scale = 1;

            double fontSize = 12;
            double tracking = 0;
            double leading = 0;
            double boxWidth = 0;
            double boxHeight = 0;
            int justification = 0;
            bool bold = false;
            bool italic = false;
            bool underline = false;
            bool strikethrough = false;
            bool? rtl = null;
            byte red = 0, green = 0, blue = 0;
            string fontName = "";

            var style = FirstRunData(engine, "StyleRun", "StyleSheet", "StyleSheetData")
                        ?? GetDictionary(engine, "StyleRun", "DefaultRunData", "StyleSheet",
                            "StyleSheetData");

            if (style != null)
            {
                fontSize = GetNumber(style, "FontSize") ?? fontSize;
                tracking = GetNumber(style, "Tracking") ?? 0;
                leading = GetNumber(style, "Leading") ?? 0;
                bold = GetBool(style, "FauxBold");
                italic = GetBool(style, "FauxItalic");
                underline = GetBool(style, "Underline");
                strikethrough = GetBool(style, "Strikethrough");

                if (style.TryGetValue("FillColor", out var fill) &&
                    fill is Dictionary<string, object?> color)
                    ReadColor(color, out red, out green, out blue);

                int fontIndex = (int)(GetNumber(style, "Font") ?? 0);
                var fontSet = GetList(GetDictionary(root, "ResourceDict"), "FontSet");
                if (fontSet != null && fontIndex >= 0 && fontIndex < fontSet.Count &&
                    fontSet[fontIndex] is Dictionary<string, object?> font)
                    fontName = GetString(font, "Name");
            }

            var paragraph = FirstRunData(engine, "ParagraphRun", "ParagraphSheet", "Properties")
                            ?? GetDictionary(engine, "ParagraphRun", "DefaultRunData", "ParagraphSheet",
                                "Properties");
            if (paragraph != null)
                justification = (int)(GetNumber(paragraph, "Justification") ?? 0);

            var shapes = GetDictionary(engine, "Rendered", "Shapes");
            if (GetNumber(shapes, "WritingDirection") is { } writing)
                rtl = writing switch { 0 => false, 1 => true, _ => (bool?)null };

            var shapeList = GetList(shapes, "Children");
            if (shapeList is { Count: > 0 } && shapeList[0] is Dictionary<string, object?> shape &&
                GetList(GetDictionary(shape, "Cookie", "Photoshop"), "BoxBounds") is { Count: 4 } box)
            {
                boxWidth = NumberAt(box, 2) - NumberAt(box, 0);
                boxHeight = NumberAt(box, 3) - NumberAt(box, 1);
            }

            if (fontSize <= 0 || fontSize > 2000) fontSize = 12;
            if (tracking is < -1000 or > 1000) tracking = 0;

            double effectiveSize = fontSize * scale;
            double lineHeight = leading > 0 ? leading : fontSize * 1.2;

            // Box text was wrapped in Photoshop; point text was not. The import
            // only applies this width when the natural line is really wider.
            double wrapWidth = boxWidth > 1 && boxHeight > lineHeight * 1.5
                ? boxWidth * scale
                : 0;

            text = new PsdTextLayer
            {
                Text = content,
                FontName = fontName,
                FontSize = effectiveSize,
                LetterSpacing = Math.Max(0, tracking) / 1000 * effectiveSize,
                LineSpacing = leading > 0 ? Math.Clamp(leading / fontSize * 100, 50, 300) : 120,
                Justification = justification,
                Red = red, Green = green, Blue = blue,
                Bold = bold,
                Italic = italic,
                Underline = underline,
                Strikethrough = strikethrough,
                Rtl = rtl,
                Rotation = Math.Atan2(b, a) * 180 / Math.PI,
                WrapWidth = wrapWidth,
            };
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException
                                       or IndexOutOfRangeException or ArgumentException
                                       or FormatException or OverflowException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Text engine data
    // ------------------------------------------------------------------

    /// <summary>Locate the engine data payload (payload follows the "tdta" tag).</summary>
    private static byte[]? FindEngineData(byte[] block)
    {
        for (int index = 56; index + 18 <= block.Length; index++)
        {
            if (!Matches(block, index, "EngineData") || !Matches(block, index + 10, "tdta"))
                continue;

            int length = ReadInt32(block, index + 14);
            int start = index + 18;
            if (length <= 0 || length > 4_000_000 || length > block.Length - start) continue;

            var data = new byte[length];
            Buffer.BlockCopy(block, start, data, 0, length);
            return data;
        }
        return null;
    }

    private static bool Matches(byte[] data, int offset, string token)
    {
        if (offset < 0 || offset + token.Length > data.Length) return false;
        for (int i = 0; i < token.Length; i++)
        {
            if (data[offset + i] != token[i]) return false;
        }
        return true;
    }

    private static double ReadDouble(byte[] data, int offset)
    {
        long bits = 0;
        for (int i = 0; i < 8; i++) bits = (bits << 8) | data[offset + i];
        return BitConverter.Int64BitsToDouble(bits);
    }

    private static int ReadInt32(byte[] data, int offset)
    {
        int value = 0;
        for (int i = 0; i < 4; i++) value = (value << 8) | data[offset + i];
        return value;
    }

    private static Dictionary<string, object?>? ParseEngineData(byte[] data) =>
        new EngineReader(data).Parse() as Dictionary<string, object?>;

    private static Dictionary<string, object?>? GetDictionary(object? node, params string[] path)
    {
        object? current = node;
        foreach (string key in path)
        {
            if (current is not Dictionary<string, object?> dict || !dict.TryGetValue(key, out current))
                return null;
        }
        return current as Dictionary<string, object?>;
    }

    private static string GetString(Dictionary<string, object?>? node, string key) =>
        node != null && node.TryGetValue(key, out var value) && value is string text ? text : "";

    private static List<object?>? GetList(Dictionary<string, object?>? node, string key) =>
        node != null && node.TryGetValue(key, out var value) ? value as List<object?> : null;

    /// <summary>First run of a run collection, falling back when the run is empty.</summary>
    private static Dictionary<string, object?>? FirstRunData(
        Dictionary<string, object?>? engine, string group, params string[] path)
    {
        var runs = GetList(GetDictionary(engine, group), "RunArray");
        if (runs is not { Count: > 0 } || runs[0] is not Dictionary<string, object?> run) return null;
        return GetDictionary(run, path);
    }

    private static double? GetNumber(Dictionary<string, object?>? node, string key) =>
        node != null && node.TryGetValue(key, out var value) && value is double number ? number : null;

    private static double NumberAt(List<object?> list, int index) =>
        index < list.Count && list[index] is double number ? number : 0;

    private static bool GetBool(Dictionary<string, object?> node, string key) =>
        node.TryGetValue(key, out var value) && value is bool flag && flag;

    private static void ReadColor(Dictionary<string, object?> color, out byte red, out byte green, out byte blue)
    {
        red = green = blue = 0;
        if (!color.TryGetValue("Type", out var typeValue) || typeValue is not double type) return;
        var values = GetList(color, "Values");
        if (values is not { Count: > 0 }) return;

        double Value(int index) => NumberAt(values, index);

        switch ((int)type)
        {
            case 1 when values.Count >= 4: // alpha, red, green, blue
                red = ToByte(Value(1));
                green = ToByte(Value(2));
                blue = ToByte(Value(3));
                break;
            case 1 when values.Count == 3:
                red = ToByte(Value(0));
                green = ToByte(Value(1));
                blue = ToByte(Value(2));
                break;
            case 0 when values.Count >= 2: // alpha, gray
            {
                byte gray = ToByte(Value(1));
                red = green = blue = gray;
                break;
            }
            case 2 when values.Count >= 5: // alpha, cyan, magenta, yellow, black
            {
                double k = 1 - Value(4);
                red = ToByte((1 - Value(1)) * k);
                green = ToByte((1 - Value(2)) * k);
                blue = ToByte((1 - Value(3)) * k);
                break;
            }
        }
    }

    private static byte ToByte(double value) =>
        (byte)Math.Clamp((int)Math.Round(value * 255), 0, 255);

    /// <summary>Small parser for Photoshop's text engine data (dictionaries and lists).</summary>
    private sealed class EngineReader
    {
        private readonly byte[] _data;
        private int _position;

        public EngineReader(byte[] data) => _data = data;

        public object? Parse()
        {
            SkipWhitespace();
            return ParseValue();
        }

        private object? ParseValue()
        {
            SkipWhitespace();
            if (_position >= _data.Length) return null;

            byte current = _data[_position];
            if (current == '<' && Peek(1) == '<')
            {
                _position += 2;
                return ParseDictionary();
            }
            if (current == '[')
            {
                _position++;
                return ParseArray();
            }
            if (current == '(') return ParseString();
            if (current == '/') return ParseName();
            return ParseAtom();
        }

        private Dictionary<string, object?> ParseDictionary()
        {
            var dictionary = new Dictionary<string, object?>(StringComparer.Ordinal);
            while (true)
            {
                SkipWhitespace();
                if (_position >= _data.Length) break;
                if (Peek(0) == '>' && Peek(1) == '>')
                {
                    _position += 2;
                    break;
                }
                if (_data[_position] != '/')
                {
                    _position++;
                    continue;
                }
                string key = ParseName();
                dictionary[key] = ParseValue();
            }
            return dictionary;
        }

        private List<object?> ParseArray()
        {
            var list = new List<object?>();
            while (true)
            {
                SkipWhitespace();
                if (_position >= _data.Length) break;
                if (_data[_position] == ']')
                {
                    _position++;
                    break;
                }
                int before = _position;
                list.Add(ParseValue());
                if (_position == before) _position++; // stray delimiter: keep moving
            }
            return list;
        }

        private string ParseName()
        {
            if (_position < _data.Length && _data[_position] == '/') _position++;
            int start = _position;
            while (_position < _data.Length && !IsDelimiter(_data[_position])) _position++;
            return Encoding.Latin1.GetString(_data, start, _position - start);
        }

        private static bool IsDelimiter(byte value) =>
            value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or
                (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or
                (byte)'(' or (byte)')' or (byte)'/';

        private object ParseAtom()
        {
            int start = _position;
            while (_position < _data.Length && !IsDelimiter(_data[_position])) _position++;
            string token = Encoding.Latin1.GetString(_data, start, _position - start);
            if (token == "true") return true;
            if (token == "false") return false;
            return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double number)
                ? number
                : 0d;
        }

        private string ParseString()
        {
            _position++; // '('

            // Engine strings are UTF-16BE behind a byte order mark; the closing
            // parenthesis is written as a single byte after the code units.
            if (Peek(0) == 0xFE && Peek(1) == 0xFF)
            {
                _position += 2;
                var builder = new StringBuilder();
                while (_position < _data.Length)
                {
                    if (_data[_position] == ')')
                    {
                        _position++;
                        break;
                    }
                    if (_position + 1 >= _data.Length) break;

                    char c = (char)((_data[_position] << 8) | _data[_position + 1]);
                    _position += 2;
                    if (c == '\\')
                    {
                        if (_position + 1 >= _data.Length) break;
                        c = (char)((_data[_position] << 8) | _data[_position + 1]);
                        _position += 2;
                    }
                    builder.Append(c);
                }
                return builder.ToString();
            }

            var bytes = new List<byte>();
            while (_position < _data.Length)
            {
                byte value = _data[_position++];
                if (value == ')') break;
                if (value != '\\')
                {
                    bytes.Add(value);
                    continue;
                }
                if (_position >= _data.Length) break;
                byte escaped = _data[_position++];
                switch (escaped)
                {
                    case (byte)'n': bytes.Add(0x0A); break;
                    case (byte)'r': bytes.Add(0x0D); break;
                    case (byte)'t': bytes.Add(0x09); break;
                    case (byte)'b': bytes.Add(0x08); break;
                    case (byte)'f': bytes.Add(0x0C); break;
                    case (byte)'\r': if (Peek(0) == '\n') _position++; break;
                    case (byte)'\n': break;
                    default:
                        if (escaped is >= (byte)'0' and <= (byte)'7')
                        {
                            int octal = escaped - '0';
                            for (int digits = 1; digits < 3 && Peek(0) is >= (byte)'0' and <= (byte)'7'; digits++)
                                octal = octal * 8 + (_data[_position++] - '0');
                            bytes.Add((byte)octal);
                        }
                        else
                        {
                            bytes.Add(escaped);
                        }
                        break;
                }
            }
            return DecodeString(bytes);
        }

        private static string DecodeString(List<byte> bytes)
        {
            if (bytes.Count == 0) return "";
            if (bytes.Count >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes.ToArray(), 2, bytes.Count - 2);

            if (bytes.Count >= 4 && bytes.Count % 2 == 0)
            {
                int zeros = 0;
                for (int i = 0; i < bytes.Count; i += 2)
                    if (bytes[i] == 0) zeros++;
                if (zeros * 2 >= bytes.Count / 2)
                    return Encoding.BigEndianUnicode.GetString(bytes.ToArray());
            }
            return Encoding.Latin1.GetString(bytes.ToArray());
        }

        private void SkipWhitespace()
        {
            while (_position < _data.Length && _data[_position] is (byte)' ' or (byte)'\t'
                       or (byte)'\r' or (byte)'\n')
                _position++;
        }

        private byte Peek(int offset) =>
            _position + offset < _data.Length ? _data[_position + offset] : (byte)0;
    }
}
