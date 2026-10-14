using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using Xunit;
using Xunit.Abstractions;

namespace LibLouis.NET.Test;

/// <summary>
/// Runs the upstream braille specs for Danish through the managed wrapper.
/// </summary>
/// <remarks>
/// These are liblouis's own expectations, so they check the wrapper end to end against thousands of
/// cases nobody here had to invent: not just that a translation succeeds, but that it produces the
/// characters upstream says it should, in both directions.
///
/// The specs live in braille-specs/ and are copied verbatim from
/// upstream/liblouis-&lt;version&gt;/tests/braille-specs/. Re-copy them when the upstream version is
/// bumped; the diff is the set of expectations that changed.
///
/// One test per spec file rather than per case. Ten thousand xunit cases makes discovery slow and
/// buries a real regression in an unreadable log; a single failure listing every mismatch is more
/// use than ten thousand separate red entries.
/// </remarks>
public class BrailleSpecTests(ITestOutputHelper output)
{
    public static TheoryData<string> SpecFiles() => BrailleSpecRunner.SpecFiles();

    [Theory]
    [MemberData(nameof(SpecFiles))]
    public void MatchesUpstreamExpectations(string specFile)
    {
        BrailleSpecRunner.Check(specFile, output);
    }

    /// <summary>
    /// The entries the specs drop, summed over every spec per construct, so coverage the harness
    /// gains or loses shows up here rather than only in output nobody reads on a passing run.
    /// </summary>
    /// <remarks>
    /// Update the numbers when they change for a known reason - upstream specs re-copied, or the
    /// harness learning to drive a construct - and say which in the commit.
    /// </remarks>
    [Fact]
    public void SkippedEntriesMatchTheRecordedTally()
    {
        var expected = new SortedDictionary<string, int>(StringComparer.Ordinal)
        {
            ["test option: expected_typeform"] = 17,
            ["test option: inputPos"] = 1,
            ["test option: mode"] = 19,
            ["test option: outputPos"] = 5070,
            ["test option: typeform"] = 629,
            ["testmode: display"] = 5,
            ["testmode: hyphenate"] = 2292,
        };

        var actual = new SortedDictionary<string, int>(StringComparer.Ordinal);

        foreach (string path in Directory.EnumerateFiles(BrailleSpecRunner.SpecDirectory, "*.yaml"))
        {
            foreach ((string construct, int count) in BrailleSpecReader.Read(path).SkippedConstructs)
            {
                actual[construct] = actual.GetValueOrDefault(construct) + count;
            }
        }

        Assert.True(
            expected.SequenceEqual(actual),
            $"The specs now have {BrailleSpecRunner.DescribeSkipped(actual)}; recorded were {BrailleSpecRunner.DescribeSkipped(expected)}.");
    }
}
