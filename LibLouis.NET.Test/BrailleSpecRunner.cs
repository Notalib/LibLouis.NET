using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

using Xunit;
using Xunit.Abstractions;

namespace LibLouis.NET.Test;

/// <summary>
/// Runs one upstream braille spec through the managed wrapper and fails with every case that did
/// not match. Shared by the test projects that check specs, which each copy theirs to
/// braille-specs/ in their output directory.
/// </summary>
internal static class BrailleSpecRunner
{
    internal static readonly string SpecDirectory =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "braille-specs");

    // tables/ is the upstream set. Nota's own tables live in nota-tables/ and no longer shadow it,
    // so the specs can be checked against the tables they were actually written for.
    private static readonly string TableDirectory =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tables");

    internal static TheoryData<string> SpecFiles()
    {
        var data = new TheoryData<string>();

        foreach (string path in Directory.EnumerateFiles(SpecDirectory, "*.yaml").OrderBy(f => f, StringComparer.Ordinal))
        {
            data.Add(Path.GetFileName(path));
        }

        return data;
    }

    public static void Check(string specFile, ITestOutputHelper output)
    {
        // Run on a thread with a generous stack, because compiling a table can recurse deeply.
        // ancient-languages-borger.utb needs somewhere between 640KB and 768KB to compile, which is
        // more than the test host hands a test, and a stack overflow kills the process rather than
        // failing the test.
        //
        // It is compilation, not translation: once a table list is compiled, translating through it
        // runs in 128KB. The first call using a table list is simply the one that pays for the
        // compile. Nothing about the input matters - ASCII overflows the same as non-BMP - and
        // liblouis caches compiled tables process-wide, so without a large stack somewhere the
        // result depends on which test happened to compile a given table first.
        Exception? failure = null;
        var worker = new Thread(
            () =>
            {
                try
                {
                    RunSpec(specFile, output);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            },
            64 * 1024 * 1024);

        worker.Start();
        worker.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.Message);
        }
    }

    private static void RunSpec(string specFile, ITestOutputHelper output)
    {
        BrailleSpec spec = BrailleSpecReader.Read(Path.Combine(SpecDirectory, specFile));

        IndexUpstreamTables();

        var mismatches = new List<string>();
        var unexpectedPasses = new List<string>();
        int checkedCount = 0;

        foreach (BrailleSpecCase testCase in spec.Cases)
        {
            string table = ResolveTable(testCase, TableCache.Value);
            Outcome actual = Run(testCase, table);
            int expectedCursor = WrapperCursors.TryGetValue($"{testCase.SpecFile}:{testCase.Line}", out int wrapperCursor)
                ? wrapperCursor
                : testCase.ExpectedCursorPosition;
            bool matched = actual.Output == testCase.Expected &&
                PositionsMatch(testCase.ExpectedOutputPositions, actual.OutputPositions) &&
                PositionsMatch(testCase.ExpectedInputPositions, actual.InputPositions) &&
                (expectedCursor < 0 || actual.CursorPosition == expectedCursor) &&
                TypeformMatches(testCase, table, actual.Typeform);
            checkedCount++;

            if (testCase.ExpectedToFail)
            {
                // Upstream reports an unexpected pass as a warning rather than an error: the case
                // is known-broken, and it passing usually means the expectation moved.
                if (matched)
                {
                    unexpectedPasses.Add(testCase.ToString());
                }
            }
            else if (!matched)
            {
                mismatches.Add($"{testCase}\n      actual: {Describe(actual, testCase)}");
            }
        }

        // What was not checked is part of the result: a spec that drops most of its entries passes as
        // easily as one that checks them all.
        string skipped = DescribeSkipped(spec.SkippedConstructs);

        output.WriteLine($"{specFile}: {checkedCount} cases checked, {skipped}");

        Assert.True(
            mismatches.Count == 0,
            $"{specFile}: {mismatches.Count} of {checkedCount} cases did not match upstream " +
            $"({unexpectedPasses.Count} xfail cases passed unexpectedly; {skipped}).\n  " +
            string.Join("\n  ", mismatches.Take(25)) +
            (mismatches.Count > 25 ? $"\n  ... and {mismatches.Count - 25} more" : string.Empty));
    }

    /// <summary>
    /// Cases whose cursor the wrapper reports differently from upstream, by spec file and line, with
    /// the cursor the wrapper gives. Their output is still checked in full.
    /// </summary>
    /// <remarks>
    /// liblouis reports the cursor two ways (lou_translateString.c, at the end of
    /// translateString): with an outputPos array, as outputPos[cursor], where the character under
    /// the cursor went; without one, as a cursor it tracked through the translation. The two can
    /// disagree. lou_checkyaml passes no outputPos unless a case checks positions, so the specs hold
    /// the tracked one, but the wrapper's Translate that takes a cursor always passes position
    /// arrays, so its callers get the other. In fr-bfu-g2_harness.yaml the cursor is on the 3 of
    /// [123, which outputPos puts at 8, ⠩; the tracked cursor says 7, ⠣, the 2. The wrapper's 8 is
    /// the one that points at the right cell.
    /// </remarks>
    private static readonly Dictionary<string, int> WrapperCursors = new(StringComparer.Ordinal)
    {
        ["fr-bfu-g2_harness.yaml:15"] = 8,
        ["fr-bfu-g2_harness.yaml:19"] = 8,
    };

    internal static string DescribeSkipped(IReadOnlyDictionary<string, int> skipped) =>
        skipped.Count == 0
            ? "no entries skipped"
            : $"{skipped.Values.Sum()} entries skipped ({string.Join(", ", skipped.Select(s => $"{s.Key}: {s.Value}"))})";

    /// <summary>
    /// What a case produced. The positions and the cursor are widechar indices, as the specs write
    /// them, and like the typeform a back-translation writes, are only collected for a case that
    /// expects them.
    /// </summary>
    private sealed record Outcome(
        string? Output,
        int[]? OutputPositions = null,
        int[]? InputPositions = null,
        int? CursorPosition = null,
        TypeForm[]? Typeform = null);

    private static bool PositionsMatch(IReadOnlyList<int>? expected, int[]? actual) =>
        expected is null || (actual is not null && expected.SequenceEqual(actual));

    private static Outcome Run(BrailleSpecCase testCase, string table)
    {
        if (testCase.Direction is TestDirection.Hyphenate or TestDirection.HyphenateBraille)
        {
            return new Outcome(Hyphenate(testCase, table));
        }

        if (testCase.Direction == TestDirection.Display)
        {
            return new Outcome(Display(testCase, table));
        }

        string display = ResolveDisplayTable(testCase.DisplayTable);
        int outputLength = Math.Max(testCase.Input.Length, testCase.Expected.Length) * 4;

        if (NamesTranslationTable(testCase.DisplayTable))
        {
            return RunWithSeparateDisplayTable(testCase, table, display, outputLength);
        }

        // Everywhere else the display table goes in front of the translation table in one list,
        // which is the same translation upstream gets, and keeps the wrapper itself under test.
        string[] tables = [display, table];
        bool backward = testCase.Direction == TestDirection.Backward;
        // A case that expects a typeform starts from a blank one for liblouis to fill in, as
        // liblouis only reports emphasis into a buffer it is given.
        TypeForm[]? typeform = Typeform(testCase, table) ??
            (testCase.ExpectedTypeform is not null ? new TypeForm[testCase.Input.EnumerateRunes().Count()] : null);

        try
        {
            if (testCase.ExpectedOutputPositions is null && testCase.ExpectedInputPositions is null &&
                testCase.CursorPosition < 0 && testCase.ExpectedTypeform is null)
            {
                return new Outcome(backward
                    ? LibLouis.Instance.BackTranslate(tables, testCase.Input, outputLength, typeform, testCase.TranslationMode)
                    : LibLouis.Instance.Translate(tables, testCase.Input, outputLength, typeform, testCase.TranslationMode));
            }

            int[] outputPositions = new int[testCase.Input.Length];
            int[] inputPositions = new int[outputLength];

            // Without a cursorPos upstream still passes a cursor, at 0 (brl_checks.c, check). The
            // wrapper takes it as a char index, so a cursorPos is moved from characters to chars.
            int cursor = testCase.CursorPosition < 0 ? 0 : Utf16IndexOfCharacter(testCase.Input, testCase.CursorPosition);

            TranslatedString result = backward
                ? LibLouis.Instance.BackTranslate(
                    tables, testCase.Input, outputLength, typeform, outputPositions, inputPositions, cursor, testCase.TranslationMode)
                : LibLouis.Instance.Translate(
                    tables, testCase.Input, outputLength, typeform, outputPositions, inputPositions, cursor, testCase.TranslationMode);

            return new Outcome(
                result.Output,
                ToWidecharPositions(result.OutputPosition, testCase.Input, result.Output),
                ToWidecharPositions(result.InputPosition, result.Output, testCase.Input),
                CharacterIndices(result.Output)[result.CursorPosition],
                result.OutputTypeForm is null ? null : ToWidecharTypeform(result.OutputTypeForm, result.Output));
        }
        catch (LibLouisException ex)
        {
            // A translation that fails outright is a mismatch, not an error: upstream marks some of
            // these xfail, and letting it throw would stop the whole file at the first one. The
            // message is carried into the comparison so a failure says why, rather than only that
            // nothing came back.
            return new Outcome($"<translation failed: {ex.Message}>");
        }
    }

    /// <summary>
    /// Turns a position array the wrapper reports back into the widechar indices the specs use.
    /// </summary>
    /// <remarks>
    /// The wrapper reports UTF-16 indices, one entry per char of <paramref name="from"/>, both
    /// halves of a surrogate pair carrying the same value. liblouis and the specs count whole
    /// characters, so this keeps one entry per character of <paramref name="from"/> and maps each
    /// value from a char index into <paramref name="to"/> to a character index. For BMP text it
    /// changes nothing, which is all the current specs contain, but the specs mean characters.
    /// </remarks>
    private static int[] ToWidecharPositions(int[] utf16Positions, string from, string to)
    {
        int[] characterOf = CharacterIndices(to);
        var positions = new List<int>();

        for (int i = 0; i < from.Length; i += char.IsSurrogatePair(from, i) ? 2 : 1)
        {
            positions.Add(characterOf[utf16Positions[i]]);
        }

        return [.. positions];
    }

    // The wrapper's typeform has one entry per char of the output; the specs mark one per
    // character, so this keeps the entry of each character's first char.
    private static TypeForm[] ToWidecharTypeform(TypeForm[] typeform, string output)
    {
        var characters = new List<TypeForm>();

        for (int i = 0; i < output.Length; i += char.IsSurrogatePair(output, i) ? 2 : 1)
        {
            characters.Add(typeform[i]);
        }

        return [.. characters];
    }

    // The char index at which a string's character of the given index starts.
    private static int Utf16IndexOfCharacter(string value, int character)
    {
        int index = 0;

        for (int i = 0; i < character; i++)
        {
            index += char.IsSurrogatePair(value, index) ? 2 : 1;
        }

        return index;
    }

    // For every char index into a string, and the index one past its end, the index of the
    // character it falls in.
    private static int[] CharacterIndices(string value)
    {
        int[] characterOf = new int[value.Length + 1];
        int character = 0;

        for (int i = 0; i < value.Length; i++)
        {
            characterOf[i] = character;

            if (!char.IsHighSurrogate(value[i]) || i + 1 == value.Length || !char.IsLowSurrogate(value[i + 1]))
            {
                character++;
            }
        }

        characterOf[value.Length] = character;
        return characterOf;
    }

    /// <summary>
    /// Hyphenates the input and writes it out the way check_hyphenation does
    /// (tools/brl_checks.c): a '-' before every character liblouis flags as a break point, and a
    /// '|' for a '2', which it reports after an existing hyphen.
    /// </summary>
    /// <remarks>
    /// Note that lou_checkyaml ignores what check_hyphenation returns, so upstream prints a
    /// hyphenation mismatch and passes anyway. Here it fails like any other case.
    /// </remarks>
    private static string Hyphenate(BrailleSpecCase testCase, string table)
    {
        // lou_hyphenate's mode is 0 for text and anything else for braille. The wrapper types it as
        // a TranslationMode, where 1 happens to be noContractions.
        var mode = testCase.Direction == TestDirection.HyphenateBraille ? (TranslationMode)1 : TranslationMode.Regular;
        string flags;

        try
        {
            flags = LibLouis.Instance.Hyphenate([table], testCase.Input, mode);
        }
        catch (Exception ex) when (ex is LibLouisException or ArgumentException)
        {
            // The wrapper refuses a word of 100 characters or more before liblouis would.
            return $"<hyphenation failed: {ex.Message}>";
        }

        // One flag per character, not per char: liblouis counts widechars.
        Rune[] characters = [.. testCase.Input.EnumerateRunes()];

        if (flags.Length != characters.Length || flags[0] != '0')
        {
            return $"<unexpected output from lou_hyphenate: {flags}>";
        }

        var result = new StringBuilder();
        result.Append(characters[0].ToString());

        for (int i = 1; i < characters.Length; i++)
        {
            if (flags[i] == '2')
            {
                result.Append('|');
            }
            else if (flags[i] != '0')
            {
                result.Append('-');
            }

            result.Append(characters[i].ToString());
        }

        return result.ToString();
    }

    /// <summary>
    /// Maps the input to dots through the table, the way check_display does (tools/brl_checks.c):
    /// lou_charToDots in ucBrl mode, one cell per character.
    /// </summary>
    /// <remarks>
    /// The wrapper's CharactersToDots takes no mode and returns liblouis's own dot patterns,
    /// LOU_DOTS (0x8000) with the dots in the low byte. ucBrl only puts those on the braille
    /// block, LOU_ROW_BRAILLE (0x2800) with the same low byte, so this does that afterwards.
    /// lou_checkyaml ignores what check_display returns, as it does for hyphenation; here a
    /// mismatch fails.
    /// </remarks>
    private static string Display(BrailleSpecCase testCase, string table)
    {
        string dots;

        try
        {
            dots = LibLouis.Instance.CharactersToDots([table], testCase.Input);
        }
        catch (LibLouisException ex)
        {
            return $"<mapping to dots failed: {ex.Message}>";
        }

        return string.Concat(dots.Select(c => (c & 0x8000) != 0 ? (char)(0x2800 | (c & 0xFF)) : c));
    }

    /// <summary>
    /// A case's typeform as liblouis takes it, one value per character of the input, or null.
    /// </summary>
    /// <remarks>
    /// computer_braille, no_translate and no_contract have bits of their own. Any other class is
    /// an emphasis class the table declares, and is <c>1 &lt;&lt; i</c> for the i-th it declares,
    /// up to emph_10 (lou_checkyaml.c, read_typeforms). lou_checkyaml looks those up in the last
    /// table read and applies them to every table of a tests block, which a FIXME there notes only
    /// works while the tables declare them alike; this looks them up in the table the case runs on.
    ///
    /// A class the table does not declare is ignored, mark string and all, because that is what
    /// read_typeforms does: it matches no name, so the value is never read as marks. en-ueb.yaml
    /// relies on it, with an xfail entry whose passage_break typeform is "not supported in YAML",
    /// and de-g2-sbs.yaml runs an acronym typeform against a table without that class.
    /// </remarks>
    private static TypeForm[]? Typeform(BrailleSpecCase testCase, string table) =>
        testCase.Typeform is null ? null : Typeform(testCase, table, testCase.Typeform, testCase.Input);

    // A typeform given as mark strings, one mark per character of text.
    private static TypeForm[] Typeform(
        BrailleSpecCase testCase, string table, IReadOnlyList<KeyValuePair<string, string>> classes, string text)
    {
        int length = text.EnumerateRunes().Count();
        var typeform = new TypeForm[length];

        foreach ((string name, string marks) in classes)
        {
            TypeForm? kind = name switch
            {
                "computer_braille" => TypeForm.Computer,
                "no_translate" => TypeForm.NoTranslation,
                "no_contract" => TypeForm.NoContract,
                _ => EmphasisClass(table, name),
            };

            if (kind is null)
            {
                continue;
            }

            // One mark per character of the input, or lou_checkyaml refuses the file
            // (read_typeform_string).
            if (marks.Length != length)
            {
                throw new InvalidDataException(
                    $"{testCase.SpecFile}:{testCase.Line}: typeform {name} has {marks.Length} marks for {length} characters");
            }

            for (int i = 0; i < marks.Length; i++)
            {
                if (marks[i] != ' ')
                {
                    typeform[i] |= kind.Value;
                }
            }
        }

        return typeform;
    }

    /// <summary>
    /// Whether a back-translation found the emphasis the case expects, mark for mark over the
    /// output (brl_checks.c, check).
    /// </summary>
    /// <remarks>
    /// The marks are one per character of the expected text, read with the same classes as an
    /// input typeform. Upstream compares over the length of the output, so the two can only be
    /// compared once the output itself matches, which the caller checks first.
    /// </remarks>
    private static bool TypeformMatches(BrailleSpecCase testCase, string table, TypeForm[]? actual) =>
        testCase.ExpectedTypeform is null ||
        (actual is not null &&
         Typeform(testCase, table, testCase.ExpectedTypeform, testCase.Expected).SequenceEqual(actual));

    // The typeform bit of an emphasis class the table declares, or null when it declares no such
    // class, or more classes before it than typeform has bits for.
    private static TypeForm? EmphasisClass(string table, string name)
    {
        if (!EmphasisClasses.TryGetValue(table, out string[]? classes))
        {
            classes = ReadEmphasisClasses(table);
            EmphasisClasses[table] = classes;
        }

        int index = Array.IndexOf(classes, name);

        return index is >= 0 and <= 9 ? (TypeForm)(1 << index) : null;
    }

    private static readonly Dictionary<string, string[]> EmphasisClasses = new(StringComparer.Ordinal);

    private static string[] ReadEmphasisClasses(string table)
    {
        nint classes = SafeNativeMethods.lou_getEmphClasses(SafeNativeMethods.Utf8(table));

        if (classes == 0)
        {
            throw new InvalidOperationException($"liblouis returned no emphasis classes for {table}");
        }

        try
        {
            var names = new List<string>();

            for (int i = 0; Marshal.ReadIntPtr(classes, i * nint.Size) is var name && name != 0; i++)
            {
                names.Add(Marshal.PtrToStringUTF8(name)!);
            }

            return [.. names];
        }
        finally
        {
            SafeNativeMethods.lou_freeEmphClasses(classes);
        }
    }

    /// <summary>
    /// Whether a display table list names a translation table, as in no.yaml's
    /// <c>unicode-without-blank.dis,no-no-g0.utb</c>, which borrows the display rules a translation
    /// table still carries.
    /// </summary>
    /// <remarks>
    /// lou_checkyaml compiles the display table apart from the translation table. The public API
    /// cannot: lou_translate compiles one list as both, so putting such a display list in front of
    /// the translation table adds the named table's translation rules too. In no.yaml that put the
    /// grade 0 table's number sign in front of the 8-dot table's digits, 299 cases in all.
    /// Inline display tables are left on the wrapper, since the specs only include character
    /// definitions in them.
    /// </remarks>
    private static bool NamesTranslationTable(string display) =>
        !display.Contains('\n', StringComparison.Ordinal) &&
        display.Split(',').Any(name => !name.Trim().EndsWith(".dis", StringComparison.OrdinalIgnoreCase));

    private static Outcome RunWithSeparateDisplayTable(
        BrailleSpecCase testCase, string table, string display, int outputLength)
    {
        uint[] input = testCase.Input.EnumerateRunes().Select(r => (uint)r.Value).ToArray();
        uint[] output = new uint[outputLength];
        int inputLength = input.Length;
        int outputCount = output.Length;
        byte[] tableList = SafeNativeMethods.Utf8(table);
        byte[] displayTableList = SafeNativeMethods.Utf8(display);

        // Straight from liblouis, so already in widechars.
        bool wantsPositions = testCase.ExpectedOutputPositions is not null || testCase.ExpectedInputPositions is not null;
        int[]? outputPositions = wantsPositions ? new int[input.Length] : null;
        int[]? inputPositions = wantsPositions ? new int[outputLength] : null;
        int[] cursor = [Math.Max(testCase.CursorPosition, 0)];

        // Sized for the output too, as liblouis writes the typeform back; the wrapper does the same.
        // A case that expects a typeform starts from a blank one for liblouis to fill in.
        int typeformLength = Math.Max(input.Length, outputLength) + 1;
        ushort[]? typeform = Typeform(testCase, table) is TypeForm[] given
            ? [.. given.Select(t => (ushort)t), .. new ushort[typeformLength - given.Length]]
            : testCase.ExpectedTypeform is not null ? new ushort[typeformLength] : null;

        int succeeded = testCase.Direction == TestDirection.Forward
            ? SafeNativeMethods._lou_translate(
                tableList, displayTableList, input, ref inputLength, output, ref outputCount,
                typeform, 0, outputPositions, inputPositions, cursor, (int)testCase.TranslationMode, 0, 0)
            : SafeNativeMethods._lou_backTranslate(
                tableList, displayTableList, input, ref inputLength, output, ref outputCount,
                typeform, 0, outputPositions, inputPositions, cursor, (int)testCase.TranslationMode, 0, 0);

        if (succeeded == 0)
        {
            return new Outcome("<translation failed>");
        }

        var result = new StringBuilder();

        foreach (uint c in output.AsSpan(0, outputCount))
        {
            result.Append(new Rune(c).ToString());
        }

        TypeForm[]? writtenTypeform = testCase.ExpectedTypeform is null
            ? null
            : [.. typeform!.Take(outputCount).Select(t => (TypeForm)t)];

        return new Outcome(
            result.ToString(), outputPositions, inputPositions?[..outputCount], cursor[0], writtenTypeform);
    }

    // Every query from every spec is resolved once, up front, and shared by every spec's test, so
    // the hundred-odd specs do not each re-run the same lou_findTable queries.
    private static readonly Lazy<Dictionary<string, string>> TableCache = new(() =>
    {
        // Every file in the directory, not a list of extensions. liblouis itself indexes whatever
        // LOUIS_TABLEPATH contains without looking at the name (metadata.c, indexTablePath ->
        // listDir), and lou_indexTables already skips a file it finds no metadata in, so a filter
        // here can only ever be wrong in one direction: it drops tables upstream would have
        // indexed. That is what it did - the extension list predated the .tbl files, so all 55 of
        // them were invisible, and .tbl is exactly where upstream now puts the metadata that
        // lou_findTable matches on. Queries that should have selected one either found nothing or
        // settled for a worse match from another language.
        LibLouis.Instance.IndexTables(Directory.EnumerateFiles(TableDirectory));

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);

        // A spec this reader cannot parse is skipped here rather than allowed to throw: the cache is
        // shared by every spec's test, so one unparseable file would otherwise fail all of them
        // instead of just its own.
        var queries = new SortedSet<string>(StringComparer.Ordinal);

        foreach (string file in Directory.EnumerateFiles(SpecDirectory, "*.yaml"))
        {
            try
            {
                foreach (BrailleSpecCase testCase in BrailleSpecReader.Read(file).Cases)
                {
                    if (testCase.TableQuery.Contains(':', StringComparison.Ordinal))
                    {
                        queries.Add(testCase.TableQuery);
                    }
                }
            }
            catch (Exception)
            {
                // Reported by that spec's own test.
            }
        }

        foreach (string query in queries)
        {
            resolved[query] = LibLouis.Instance.FindTable(query) ?? string.Empty;
        }

        return resolved;
    });

    private static void IndexUpstreamTables() => _ = TableCache.Value;

    /// <summary>
    /// Resolving a table query is what lou_findTable does, and the specs assert which file a query
    /// should select, so this covers table resolution as well as translation.
    /// </summary>
    private static string ResolveTable(BrailleSpecCase testCase, Dictionary<string, string> cache)
    {
        // A table is given three ways: as a query for lou_findTable, as a plain file name, or as an
        // inline table written as a block scalar. Inline content is the only one containing a
        // newline; a query is always key:value pairs, so a colon separates the other two.
        if (testCase.TableQuery.Contains('\n', StringComparison.Ordinal))
        {
            return Materialize(testCase.TableQuery, ".utb");
        }

        if (!testCase.TableQuery.Contains(':', StringComparison.Ordinal))
        {
            return Path.Combine(TableDirectory, testCase.TableQuery);
        }

        if (!cache.TryGetValue(testCase.TableQuery, out string? resolved))
        {
            resolved = LibLouis.Instance.FindTable(testCase.TableQuery) ?? string.Empty;
            cache[testCase.TableQuery] = resolved;
        }

        Assert.False(
            string.IsNullOrEmpty(resolved),
            $"No table matched the query '{testCase.TableQuery}' from {testCase.SpecFile}:{testCase.Line}");

        if (testCase.AssertMatch is not null)
        {
            Assert.True(
                string.Equals(Path.GetFileName(resolved), testCase.AssertMatch, StringComparison.Ordinal),
                $"Query '{testCase.TableQuery}' resolved to {Path.GetFileName(resolved)}, " +
                $"but {testCase.SpecFile}:{testCase.Line} asserts {testCase.AssertMatch}");
        }

        return resolved;
    }

    /// <summary>
    /// A spec's display table is usually a file name, but it can also be an inline table written as
    /// a YAML block scalar, for instance to include the standard one and then override a character.
    /// liblouis only takes paths, so the inline form is written out next to the tables, where the
    /// includes inside it resolve.
    /// </summary>
    private static string ResolveDisplayTable(string display) =>
        display.Contains('\n', StringComparison.Ordinal)
            ? Materialize(display, ".dis")
            : Path.Combine(TableDirectory, display);

    /// <summary>
    /// Writes an inline table out next to the tables, where the include lines inside it resolve.
    /// liblouis only takes paths, and specs may define a display or translation table inline as a
    /// block scalar rather than naming a file — usually to include a standard table and override a
    /// rule or two.
    /// </summary>
    private static string Materialize(string content, string extension)
    {
        string hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(content)))[..8];
        string path = Path.Combine(TableDirectory, $"inline-{hash}{extension}");

        if (!File.Exists(path))
        {
            File.WriteAllText(path, content);
        }

        return path;
    }

    private static string Describe(string? value) =>
        value is null
            ? "<translation failed>"
            : string.Concat(value.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"\\u{(int)c:X4}"));

    // The positions are only shown where the case checks them, and then both sides, so a position
    // failure on matching output says which list disagreed.
    private static string Describe(Outcome actual, BrailleSpecCase testCase)
    {
        var description = new StringBuilder(Describe(actual.Output));

        if (testCase.ExpectedOutputPositions is not null)
        {
            description.Append(
                $"\n      outputPos: expected [{string.Join(", ", testCase.ExpectedOutputPositions)}], " +
                $"actual [{string.Join(", ", actual.OutputPositions ?? [])}]");
        }

        if (testCase.ExpectedCursorPosition >= 0)
        {
            description.Append($"\n      cursorPos: expected {testCase.ExpectedCursorPosition}, actual {actual.CursorPosition}");
        }

        if (testCase.ExpectedInputPositions is not null)
        {
            description.Append(
                $"\n      inputPos: expected [{string.Join(", ", testCase.ExpectedInputPositions)}], " +
                $"actual [{string.Join(", ", actual.InputPositions ?? [])}]");
        }

        if (testCase.ExpectedTypeform is not null)
        {
            description.Append(
                $"\n      typeform: expected {string.Join(", ", testCase.ExpectedTypeform.Select(c => $"{c.Key} '{c.Value}'"))}, " +
                $"actual [{string.Join(", ", (actual.Typeform ?? []).Select(t => (int)t))}]");
        }

        return description.ToString();
    }
}
