using System;
using System.IO;
using System.Linq;

using Xunit;

namespace LibLouis.NET.Test;

/// <summary>
/// On a back-translation liblouis writes the emphasis it found into the typeform buffer, one
/// entry per output character (lou_backTranslateString.c, backTranslateString). The wrapper
/// keeps that buffer to itself, as it is output-sized, and returns it as
/// <see cref="TranslatedString.OutputTypeForm"/>.
/// </summary>
/// <remarks>
/// The cases come from en-ueb-g1_backward.yaml. en-ueb-g1.ctb declares italic, underline and bold
/// as its first three emphasis classes, so they come back as the bits TypeForm names that way.
/// </remarks>
public class BackTranslateTypeFormTests
{
    private static readonly string[] Tables =
        [.. new[] { "unicode-without-blank.dis", "en-ueb-g1.ctb" }
            .Select(t => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tables", t))];

    private static TranslatedString BackTranslate(string braille, TypeForm[]? typeform)
    {
        int outputLength = braille.Length * 4;

        return LibLouis.Instance.BackTranslate(
            Tables,
            braille,
            outputLength,
            typeform,
            new int[braille.Length],
            new int[outputLength],
            0,
            TranslationMode.Regular);
    }

    private static TranslatedString BackTranslate(string braille) =>
        BackTranslate(braille, new TypeForm[braille.Length]);

    private const TypeForm None = TypeForm.PlainText;

    [Theory]
    [InlineData("⠨⠆⠞⠑⠎⠞", TypeForm.Italic)]
    [InlineData("⠸⠆⠞⠑⠎⠞", TypeForm.Underline)]
    [InlineData("⠘⠆⠞⠑⠎⠞", TypeForm.Bold)]
    public void LetterIndicatorMarksTheFirstCharacter(string braille, TypeForm emphasis)
    {
        TranslatedString result = BackTranslate(braille);

        Assert.Equal("test", result.Output);
        Assert.Equal([emphasis, None, None, None], result.OutputTypeForm);
    }

    [Fact]
    public void LetterIndicatorInTheMiddleMarksOnlyThatCharacter()
    {
        TranslatedString result = BackTranslate("⠁⠨⠆⠃⠉");

        Assert.Equal("abc", result.Output);
        Assert.Equal([None, TypeForm.Italic, None], result.OutputTypeForm);
    }

    [Fact]
    public void WordIndicatorMarksTheWholeWord()
    {
        TranslatedString result = BackTranslate("⠨⠂⠺⠕⠗⠙⠨⠄");

        Assert.Equal("word", result.Output);
        Assert.Equal(Enumerable.Repeat(TypeForm.Italic, 4), result.OutputTypeForm!);
    }

    [Fact]
    public void PhraseIndicatorCarriesAcrossTheSpace()
    {
        TranslatedString result = BackTranslate("⠨⠶⠓⠊ ⠞⠓⠑⠗⠑⠨⠄");

        Assert.Equal("hi there", result.Output);
        Assert.Equal(Enumerable.Repeat(TypeForm.Italic, 8), result.OutputTypeForm!);
    }

    [Fact]
    public void NestedEmphasisCombinesTheBits()
    {
        TranslatedString result = BackTranslate("⠨⠂⠘⠂⠞⠑⠎⠞⠘⠄⠨⠄");

        Assert.Equal("test", result.Output);
        Assert.Equal(Enumerable.Repeat(TypeForm.Italic | TypeForm.Bold, 4), result.OutputTypeForm!);
    }

    /// <summary>
    /// liblouis only records emphasis into a buffer it is given, so without a formtype array the
    /// property is null rather than an invented all-plain array.
    /// </summary>
    [Fact]
    public void IsNullWhenNoTypeFormWasPassed()
    {
        TranslatedString result = BackTranslate("⠁⠃⠉", null);

        Assert.Equal("abc", result.Output);
        Assert.Null(result.OutputTypeForm);
    }

    /// <summary>
    /// The typeform is per output character, not per input cell: four cells give three digits
    /// here. What the caller passed in is neither read nor overwritten.
    /// </summary>
    [Fact]
    public void FollowsTheOutputAndLeavesTheCallersArrayAlone()
    {
        const string braille = "⠼⠁⠃⠉";
        TypeForm[] typeform = new TypeForm[braille.Length];
        Array.Fill(typeform, TypeForm.Underline);

        TranslatedString result = BackTranslate(braille, typeform);

        Assert.Equal("123", result.Output);
        Assert.Equal([None, None, None], result.OutputTypeForm);
        Assert.All(typeform, t => Assert.Equal(TypeForm.Underline, t));
    }

    /// <summary>
    /// A forward translation writes dot 7/8 flags into the buffer, not emphasis, so it does not
    /// report a typeform.
    /// </summary>
    [Fact]
    public void ForwardTranslationReportsNone()
    {
        TranslatedString result = LibLouis.Instance.Translate(
            Tables,
            "test",
            16,
            new TypeForm[4],
            new int[4],
            new int[16],
            0,
            TranslationMode.Regular);

        Assert.NotNull(result.OutputDots78);
        Assert.Null(result.OutputTypeForm);
    }
}
