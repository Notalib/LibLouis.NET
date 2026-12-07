using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using SharpYaml;
using SharpYaml.Events;

namespace LibLouis.NET.Test;

/// <summary>
/// One translation case from an upstream braille spec.
/// </summary>
public sealed record BrailleSpecCase(
    string SpecFile,
    int Line,
    string TableQuery,
    string? AssertMatch,
    string DisplayTable,
    string Input,
    string Expected,
    TestDirection Direction,
    bool ExpectedToFail,
    IReadOnlyList<int>? ExpectedOutputPositions = null,
    IReadOnlyList<int>? ExpectedInputPositions = null,
    TranslationMode TranslationMode = TranslationMode.Regular,
    int CursorPosition = -1,
    int ExpectedCursorPosition = -1,
    IReadOnlyList<KeyValuePair<string, string>>? Typeform = null,
    IReadOnlyList<KeyValuePair<string, string>>? ExpectedTypeform = null)
{
    public override string ToString() =>
        $"{SpecFile}:{Line} {Direction} {Describe(Input)} -> {Describe(Expected)}";

    // Braille output is mostly U+28xx, which is unreadable in a test runner's output, so show the
    // code points for anything outside printable ASCII.
    private static string Describe(string value) =>
        value.All(c => c is >= ' ' and <= '~')
            ? $"\"{value}\""
            : string.Concat(value.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}"));
}

/// <summary>
/// A parsed spec: the cases it yields, and how many spec entries were dropped for each construct
/// that was recognised but not driven, so what is being skipped stays visible rather than becoming
/// invisible coverage loss.
/// </summary>
public sealed record BrailleSpec(
    IReadOnlyList<BrailleSpecCase> Cases,
    IReadOnlyDictionary<string, int> SkippedConstructs);

public enum TestDirection
{
    Forward,
    Backward,

    /// <summary>Hyphenate the input as text, and compare it marked up with its break points.</summary>
    Hyphenate,

    /// <summary>The same, with the input as braille.</summary>
    HyphenateBraille,

    /// <summary>Map the input to dots through the table's display rules.</summary>
    Display,
}

/// <summary>
/// How a spec entry's two values are used. The distinction matters: the backward leg of
/// bothDirections swaps input and expected (lou_checkyaml.c:900-902), while an explicit
/// backward testmode does not (lou_checkyaml.c:892-895).
/// </summary>
public enum TestMode
{
    Forward,
    Backward,
    BothDirections,
    Hyphenate,
    HyphenateBraille,
    Display,

    /// <summary>A liblouis feature this harness recognises but does not drive yet.</summary>
    Unsupported,
}

/// <summary>
/// Reads liblouis braille spec files.
/// </summary>
/// <remarks>
/// These files are not YAML mappings and cannot be deserialised. A single document repeats
/// <c>table</c>, <c>flags</c> and <c>tests</c> at the same level, which duplicate key handling
/// would collapse or reject. lou_checkyaml treats the file as an event stream where each key
/// mutates parser state, and <c>tests</c> executes against whatever is current
/// (tools/lou_checkyaml.c:1087-1139), so this reader does the same over SharpYaml's IParser.
///
/// Consecutive <c>table</c> keys accumulate rather than replace: the following <c>tests</c> block
/// runs once per accumulated table. A <c>flags</c> block, by contrast, applies to the single
/// <c>tests</c> block that follows it and no further: lou_checkyaml declares
/// <c>int testmode = MODE_DEFAULT;</c> <em>inside</em> its loop over these keys
/// (tools/lou_checkyaml.c:1138), so a <c>tests</c> block with no <c>flags</c> of its own runs
/// forward rather than inheriting whatever came before it.
///
/// Constructs fall into three groups. Those the harness drives are turned into cases. Those
/// liblouis supports but the harness does not drive yet are counted in
/// <see cref="BrailleSpec.SkippedConstructs"/> and their cases dropped. Anything else throws, so a
/// spec using something nobody has looked at fails loudly rather than quietly testing less than it
/// appears to.
/// </remarks>
public static class BrailleSpecReader
{
    public static BrailleSpec Read(string path)
    {
        string specFile = Path.GetFileName(path);
        var cases = new List<BrailleSpecCase>();
        var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);

        using var reader = new StreamReader(path);
        var parser = Parser.CreateParser(reader);

        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        parser.Consume<MappingStart>();

        string displayTable = string.Empty;
        var tables = new List<(string Query, string? AssertMatch)>();

        // The mode a tests block runs in when it carries no flags of its own: MODE_DEFAULT, which
        // is MODE_TRANSLATION_FORWARD (tools/lou_checkyaml.c:56).
        const TestMode defaultMode = TestMode.Forward;

        TestMode mode = defaultMode;
        string? unsupportedMode = null;

        // Consecutive table keys accumulate, but the first one after a tests block starts a fresh
        // set rather than adding to the one just used.
        bool tablesUsed = false;

        while (parser.Current is not MappingEnd)
        {
            string key = parser.Consume<Scalar>().Value;

            switch (key)
            {
                case "display":
                    displayTable = ReadTableValue(parser).Query;
                    break;

                case "table":
                    if (tablesUsed)
                    {
                        tables.Clear();
                        tablesUsed = false;
                    }

                    tables.Add(ReadTableValue(parser));
                    break;

                case "flags":
                    (mode, unsupportedMode) = ReadFlags(parser);
                    break;

                case "tests":
                    ReadTests(parser, specFile, tables, displayTable, mode, unsupportedMode, cases, skipped);
                    tablesUsed = true;

                    // A flags block is spent by the tests block it precedes. Carrying it further
                    // would run a bare tests block in the wrong direction, which is not a
                    // disagreement the spec can express: en-us-g2.yaml follows a bothDirections
                    // block with a bare one whose cases only make sense forward.
                    (mode, unsupportedMode) = (defaultMode, null);
                    break;

                default:
                    throw new NotSupportedException(
                        $"{specFile}: unsupported top level key '{key}'. See lou_checkyaml.c for the " +
                        "full format.");
            }
        }

        return new BrailleSpec(cases, skipped);
    }

    /// <summary>
    /// A table value is either a file name or a query mapping. Queries are passed to lou_findTable
    /// as "key:value key:value"; __assert-match is a harness directive, not part of the query.
    /// </summary>
    private static (string Query, string? AssertMatch) ReadTableValue(IParser parser)
    {
        if (parser.Current is Scalar scalar)
        {
            parser.MoveNext();
            return (scalar.Value, null);
        }

        parser.Consume<MappingStart>();

        var terms = new List<string>();
        string? assertMatch = null;

        while (parser.Current is not MappingEnd)
        {
            string key = parser.Consume<Scalar>().Value;
            string value = parser.Consume<Scalar>().Value;

            if (key == "__assert-match")
            {
                assertMatch = value;
            }
            else
            {
                terms.Add($"{key}:{value}");
            }
        }

        parser.Consume<MappingEnd>();

        return (string.Join(' ', terms), assertMatch);
    }

    private static (TestMode Mode, string? Unsupported) ReadFlags(IParser parser)
    {
        parser.Consume<MappingStart>();

        TestMode mode = TestMode.Forward;
        string? unsupported = null;

        while (parser.Current is not MappingEnd)
        {
            string key = parser.Consume<Scalar>().Value;
            string value = parser.Consume<Scalar>().Value;

            if (key != "testmode")
            {
                throw new NotSupportedException($"unsupported flag '{key}'");
            }

            (mode, unsupported) = ParseTestMode(value);
        }

        parser.Consume<MappingEnd>();

        return (mode, unsupported);
    }

    /// <summary>
    /// An unrecognised mode throws, so a mode upstream adds is noticed rather than skipped.
    /// </summary>
    private static (TestMode Mode, string? Unsupported) ParseTestMode(string value) => value switch
    {
        "forward" => (TestMode.Forward, null),
        "backward" => (TestMode.Backward, null),
        "bothDirections" => (TestMode.BothDirections, null),
        "hyphenate" => (TestMode.Hyphenate, null),
        "hyphenateBraille" => (TestMode.HyphenateBraille, null),
        "display" => (TestMode.Display, null),
        _ => throw new NotSupportedException($"unsupported testmode '{value}'"),
    };

    private static void ReadTests(
        IParser parser,
        string specFile,
        List<(string Query, string? AssertMatch)> tables,
        string displayTable,
        TestMode mode,
        string? unsupportedMode,
        List<BrailleSpecCase> cases,
        IDictionary<string, int> skipped)
    {
        parser.Consume<SequenceStart>();

        while (parser.Current is not SequenceEnd)
        {
            SequenceStart entryStart = parser.Consume<SequenceStart>();
            int line = (int)entryStart.Start.Line;

            // An entry is [input, expected] or [description, input, expected], the second form
            // labelling a group of cases. They are told apart by what follows the first two
            // scalars: another scalar means the first was a label.
            string first = Unescape(parser.Consume<Scalar>().Value);
            string second = Unescape(parser.Consume<Scalar>().Value);
            string input, expected;

            if (parser.Current is Scalar)
            {
                input = second;
                expected = Unescape(parser.Consume<Scalar>().Value);
            }
            else
            {
                input = first;
                expected = second;
            }

            var options = new EntryOptions { Mode = mode, UnsupportedMode = unsupportedMode };

            if (parser.Current is MappingStart)
            {
                ReadTestOptions(parser, options);
            }

            parser.Consume<SequenceEnd>();

            TestMode entryMode = options.Mode;
            XFail xfail = options.XFail;
            int[]? outputPositions = options.OutputPositions;
            int[]? inputPositions = options.InputPositions;
            TranslationMode translationMode = options.TranslationMode;
            int cursor = options.CursorPosition;
            int expectedCursor = options.ExpectedCursorPosition;
            IReadOnlyList<KeyValuePair<string, string>>? typeform = options.Typeform;
            IReadOnlyList<KeyValuePair<string, string>>? expectedTypeform = options.ExpectedTypeform;

            // Counted once per dropped entry, under the construct that dropped it, so the tally says
            // how much of the spec went unchecked.
            if (options.Unsupported is string unsupported)
            {
                skipped[unsupported] = skipped.TryGetValue(unsupported, out int n) ? n + 1 : 1;
                continue;
            }

            // A cursor belongs to the input of one direction, so lou_checkyaml refuses it on an entry
            // run both ways (lou_checkyaml.c, read_options).
            if (cursor >= 0 && entryMode == TestMode.BothDirections)
            {
                throw new NotSupportedException($"{specFile}:{line}: cursorPos with testmode bothDirections");
            }

            // A typeform describes the input of a forward translation, so lou_checkyaml takes it
            // nowhere else (read_options).
            if (typeform is not null && entryMode != TestMode.Forward)
            {
                throw new NotSupportedException($"{specFile}:{line}: typeform with testmode {entryMode}");
            }

            // An expected_typeform is the emphasis a back-translation finds, so lou_checkyaml takes
            // it with testmode backward only (read_options).
            if (expectedTypeform is not null && entryMode != TestMode.Backward)
            {
                throw new NotSupportedException($"{specFile}:{line}: expected_typeform with testmode {entryMode}");
            }

            foreach ((string query, string? assertMatch) in tables)
            {
                // A hyphenation entry is the word and the word marked up with its break points,
                // checked against the translation table alone (lou_checkyaml.c:905-909).
                if (entryMode is TestMode.Hyphenate or TestMode.HyphenateBraille)
                {
                    cases.Add(new BrailleSpecCase(
                        specFile, line, query, assertMatch, displayTable,
                        input, expected,
                        entryMode == TestMode.Hyphenate ? TestDirection.Hyphenate : TestDirection.HyphenateBraille,
                        xfail != XFail.None));
                }

                // A display entry is characters and the Unicode braille the table displays them as,
                // checked against the table entry itself rather than the display key
                // (lou_checkyaml.c:910-912).
                if (entryMode == TestMode.Display)
                {
                    cases.Add(new BrailleSpecCase(
                        specFile, line, query, assertMatch, displayTable,
                        input, expected, TestDirection.Display, xfail != XFail.None));
                }

                // Forward compares translate(input) with expected. An explicit backward testmode
                // means the entry is already written braille-first, so it is not swapped. The
                // backward leg of bothDirections is: the expected braille is the input, and the
                // original text is what back translation should produce.
                //
                // The positions follow the same rule. outputPos has an entry per input character and
                // inputPos one per output character, so the swapped leg swaps them as well
                // (lou_checkyaml.c:929-932).
                if (entryMode is TestMode.Forward or TestMode.BothDirections)
                {
                    cases.Add(new BrailleSpecCase(
                        specFile, line, query, assertMatch, displayTable,
                        input, expected, TestDirection.Forward, xfail.HasFlag(XFail.Forward),
                        outputPositions, inputPositions, translationMode, cursor, expectedCursor, typeform));
                }

                if (entryMode == TestMode.Backward)
                {
                    cases.Add(new BrailleSpecCase(
                        specFile, line, query, assertMatch, displayTable,
                        input, expected, TestDirection.Backward, xfail.HasFlag(XFail.Backward),
                        outputPositions, inputPositions, translationMode, cursor, expectedCursor,
                        ExpectedTypeform: expectedTypeform));
                }
                else if (entryMode == TestMode.BothDirections)
                {
                    cases.Add(new BrailleSpecCase(
                        specFile, line, query, assertMatch, displayTable,
                        expected, input, TestDirection.Backward, xfail.HasFlag(XFail.Backward),
                        inputPositions, outputPositions, translationMode));
                }
            }
        }

        parser.Consume<SequenceEnd>();
    }

    [Flags]
    private enum XFail
    {
        None = 0,
        Forward = 1,
        Backward = 2,
        Both = Forward | Backward,
    }

    /// <summary>
    /// What an entry's options say, starting from what its tests block says.
    /// </summary>
    private sealed class EntryOptions
    {
        public XFail XFail { get; set; }

        public TestMode Mode { get; set; }

        public string? UnsupportedMode { get; set; }

        // Kept apart from the mode: a testmode later in the same options may replace the mode, but
        // must not bring back an entry an unsupported option has already dropped.
        public string? UnsupportedOption { get; set; }

        public string? Unsupported => UnsupportedOption ?? UnsupportedMode;

        public int[]? OutputPositions { get; set; }

        public int[]? InputPositions { get; set; }

        public TranslationMode TranslationMode { get; set; }

        public int CursorPosition { get; set; } = -1;

        public int ExpectedCursorPosition { get; set; } = -1;

        public IReadOnlyList<KeyValuePair<string, string>>? Typeform { get; set; }

        public IReadOnlyList<KeyValuePair<string, string>>? ExpectedTypeform { get; set; }
    }

    private static void ReadTestOptions(IParser parser, EntryOptions options)
    {
        parser.Consume<MappingStart>();

        while (parser.Current is not MappingEnd)
        {
            string key = parser.Consume<Scalar>().Value;

            switch (key)
            {
                case "xfail":
                    options.XFail = ReadXFail(parser);
                    break;

                case "testmode":
                    (TestMode mode, string? unsupportedMode) = ParseTestMode(parser.Consume<Scalar>().Value);
                    options.Mode = mode;
                    options.UnsupportedMode = unsupportedMode;
                    break;

                case "outputPos":
                    options.OutputPositions = ReadPositions(parser);
                    break;

                case "inputPos":
                    options.InputPositions = ReadPositions(parser);
                    break;

                case "mode":
                    options.TranslationMode = ReadTranslationMode(parser);
                    break;

                case "cursorPos":
                    (options.CursorPosition, options.ExpectedCursorPosition) = ReadCursorPosition(parser);
                    break;

                case "typeform":
                    options.Typeform = ReadTypeform(parser);
                    break;

                case "expected_typeform":
                    options.ExpectedTypeform = ReadTypeform(parser);
                    break;

                // Options liblouis supports that this harness does not drive. Each changes what the
                // expected output means, so running the case without honouring it would compare
                // against the wrong thing. The value is consumed and the case dropped.
                case "cursorOutPos":
                case "maxOutputLength":
                case "realInputLength":
                    parser.SkipThisAndNestedEvents();
                    options.UnsupportedOption ??= $"test option: {key}";
                    break;

                default:
                    throw new NotSupportedException($"unsupported test option '{key}'");
            }
        }

        parser.Consume<MappingEnd>();
    }

    /// <summary>
    /// A cursorPos: the cursor's widechar index before translation, or a pair of it and where the
    /// cursor should be after, which is then checked (lou_checkyaml.c, read_cursorPos).
    /// </summary>
    private static (int Cursor, int Expected) ReadCursorPosition(IParser parser)
    {
        if (parser.Current is Scalar)
        {
            return (ParseInt(parser.Consume<Scalar>().Value), -1);
        }

        parser.Consume<SequenceStart>();
        int cursor = ParseInt(parser.Consume<Scalar>().Value);
        int expected = ParseInt(parser.Consume<Scalar>().Value);
        parser.Consume<SequenceEnd>();

        return (cursor, expected);
    }

    /// <summary>
    /// A typeform: for each typeform class, a string with a mark under every character of the
    /// input it applies to. Kept as written, since what bit a class is depends on the table, which
    /// is resolved when the case runs (lou_checkyaml.c, read_typeforms).
    /// </summary>
    private static KeyValuePair<string, string>[] ReadTypeform(IParser parser)
    {
        parser.Consume<MappingStart>();

        var typeform = new List<KeyValuePair<string, string>>();

        while (parser.Current is not MappingEnd)
        {
            string name = parser.Consume<Scalar>().Value;
            typeform.Add(new(name, parser.Consume<Scalar>().Value));
        }

        parser.Consume<MappingEnd>();

        return [.. typeform];
    }

    private static int ParseInt(string value) => int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);

    /// <summary>
    /// A mode list, the names lou_checkyaml accepts OR'd together (lou_checkyaml.c, read_mode).
    /// </summary>
    private static TranslationMode ReadTranslationMode(IParser parser)
    {
        parser.Consume<SequenceStart>();

        var mode = TranslationMode.Regular;

        while (parser.Current is not SequenceEnd)
        {
            string name = parser.Consume<Scalar>().Value;

            mode |= name switch
            {
                "noContractions" => TranslationMode.noContractions,
                "compbrlAtCursor" => TranslationMode.ComputerBrailleAtCursor,
                "dotsIO" => TranslationMode.DotsIO,
                "compbrlLeftCursor" => TranslationMode.ComputerBrailleLeftOfCursor,
                "ucBrl" => TranslationMode.UnicodeBraille,
                "noUndefined" => TranslationMode.NoUndefined,
                "partialTrans" => TranslationMode.PartialTranslation,
                _ => throw new NotSupportedException($"unsupported mode '{name}'"),
            };
        }

        parser.Consume<SequenceEnd>();

        return mode;
    }

    /// <summary>
    /// An outputPos or inputPos list: widechar indices, which on the UCS-4 build the runtime
    /// packages ship are code points (lou_checkyaml.c, read_inPos and read_outPos).
    /// </summary>
    private static int[] ReadPositions(IParser parser)
    {
        parser.Consume<SequenceStart>();

        var positions = new List<int>();

        while (parser.Current is not SequenceEnd)
        {
            positions.Add(ParseInt(parser.Consume<Scalar>().Value));
        }

        parser.Consume<SequenceEnd>();

        return [.. positions];
    }

    /// <summary>
    /// xfail is either a scalar, where only "false" and "off" are falsy
    /// (tools/lou_checkyaml.c:379-389), or a mapping naming the failing directions.
    /// </summary>
    private static XFail ReadXFail(IParser parser)
    {
        if (parser.Current is Scalar scalar)
        {
            parser.MoveNext();
            return scalar.Value is "false" or "off" ? XFail.None : XFail.Both;
        }

        parser.Consume<MappingStart>();

        var xfail = XFail.None;

        while (parser.Current is not MappingEnd)
        {
            string key = parser.Consume<Scalar>().Value;
            string value = parser.Consume<Scalar>().Value;
            bool set = value is not ("false" or "off");

            if (set)
            {
                xfail |= key switch
                {
                    "forward" => XFail.Forward,
                    "backward" => XFail.Backward,
                    _ => throw new NotSupportedException($"unsupported xfail direction '{key}'"),
                };
            }
        }

        parser.Consume<MappingEnd>();

        return xfail;
    }

    /// <summary>
    /// The specs use single quoted scalars, where YAML performs no escape processing at all, and
    /// rely on liblouis to interpret the escapes itself. This mirrors liblouis's own parser,
    /// <c>parseCharsInternal</c> (liblouis/compileTranslationTable.c:1263), which lou_checkyaml
    /// reaches through <c>_lou_extParseChars</c> for both the input and the expected value of every
    /// case (tools/brl_checks.c:162 and :222). Without the <c>\\</c> case, 'at\\bliver' parses as
    /// two backslashes and translates to two cells where one is expected.
    /// </summary>
    /// <remarks>
    /// Note what is deliberately absent. <c>\u</c> is not a liblouis escape at all: the specs write
    /// it only in double quoted scalars, where YAML decodes it before the reader sees it, exactly as
    /// libyaml does for upstream. <c>\"</c> is the same — a double quoted <c>"\""</c> arrives here as
    /// a bare quote — and a <c>\"</c> that does survive YAML is QUOTESUB to liblouis, its stand-in
    /// for a double quote inside a table string, not a quote.
    ///
    /// <c>\y</c> and <c>\z</c> take five and eight hex digits and need a UCS-4 build, which is what
    /// build_runtime_packages.sh configures. A value above the BMP becomes a surrogate pair here,
    /// which the marshaller turns back into the single widechar upstream gives liblouis.
    ///
    /// Upstream treats a malformed escape as a compile error and returns an empty string, which
    /// would quietly reduce a case to a comparison of two empty strings. This throws instead, for
    /// the same reason the reader throws on a construct nobody has looked at.
    /// </remarks>
    private static string Unescape(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);

        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\')
            {
                builder.Append(value[i]);
                continue;
            }

            if (i + 1 >= value.Length)
            {
                throw new NotSupportedException(
                    $"'{value}' ends in a backslash, which is not a complete escape.");
            }

            // i is the escape letter from here on, so the digits of \x and friends start at i + 1.
            char escape = value[++i];

            int single = escape switch
            {
                '\\' => '\\',
                'e' => 0x1b,
                'f' => 12,
                'n' => 10,
                'r' => 13,
                's' => ' ',
                't' => 9,
                'v' => 11,
                'w' => 0xffff, // LOU_ENDSEGMENT
                '"' => 28,     // QUOTESUB
                _ => -1,
            };

            if (single >= 0)
            {
                builder.Append((char)single);
                continue;
            }

            // The capitals are the deprecated spellings; liblouis warns but accepts them.
            int digits = escape switch
            {
                'x' or 'X' => 4,
                'y' or 'Y' => 5,
                'z' or 'Z' => 8,
                _ => 0,
            };

            if (digits == 0)
            {
                throw new NotSupportedException(
                    $"unsupported escape '\\{escape}' in '{value}'. See parseCharsInternal in " +
                    "liblouis/compileTranslationTable.c for the set liblouis accepts.");
            }

            if (i + digits >= value.Length || !TryParseHex(value.AsSpan(i + 1, digits), out uint code))
            {
                throw new NotSupportedException(
                    $"'\\{escape}' in '{value}' needs {digits} hexadecimal digits.");
            }

            i += digits;

            if (code <= 0xffff)
            {
                // A cast rather than ConvertFromUtf32, so an unpaired surrogate survives the way it
                // does in a widechar.
                builder.Append((char)code);
            }
            else if (code <= 0x10ffff)
            {
                builder.Append(char.ConvertFromUtf32((int)code));
            }
            else
            {
                throw new NotSupportedException(
                    $"'\\{escape}' in '{value}' is U+{code:X}, which a .NET string cannot hold.");
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Exactly the digits <c>hexValue</c> accepts (compileTranslationTable.c:1233), rather than
    /// <see cref="NumberStyles.HexNumber"/>, which would also allow surrounding white space.
    /// </summary>
    private static bool TryParseHex(ReadOnlySpan<char> digits, out uint value)
    {
        value = 0;

        foreach (char digit in digits)
        {
            int parsed = digit switch
            {
                >= '0' and <= '9' => digit - '0',
                >= 'a' and <= 'f' => digit - 'a' + 10,
                >= 'A' and <= 'F' => digit - 'A' + 10,
                _ => -1,
            };

            if (parsed < 0)
            {
                return false;
            }

            value = (value << 4) | (uint)parsed;
        }

        return true;
    }
}
