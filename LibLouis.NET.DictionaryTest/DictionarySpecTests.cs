using Xunit;
using Xunit.Abstractions;

namespace LibLouis.NET.Test;

/// <summary>
/// Runs upstream's dictionary harnesses, the specs that check a table against its whole word list.
/// </summary>
/// <remarks>
/// Kept out of LibLouis.NET.Test for their size: nearly two million cases, all of them driven, that
/// take the run from seconds to minutes. They exercise the same harness as the other specs, so a failure here is a
/// table or wrapper disagreement with upstream, never a harness of their own.
/// </remarks>
public class DictionarySpecTests(ITestOutputHelper output)
{
    public static TheoryData<string> SpecFiles() => BrailleSpecRunner.SpecFiles();

    [Theory]
    [MemberData(nameof(SpecFiles))]
    public void MatchesUpstreamExpectations(string specFile)
    {
        BrailleSpecRunner.Check(specFile, output);
    }
}
