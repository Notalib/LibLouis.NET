namespace LibLouis.NET;

public class TranslatedString
{
    public required string Output { get; set; }

    /// <summary>
    /// For each char of the input, the index into <see cref="Output"/> it translated to. One entry
    /// per char, so <c>OutputPosition.Length</c> equals the input's length and no slicing is
    /// needed. Both halves of a surrogate pair report the same position.
    /// </summary>
    /// <remarks>
    /// A UTF-16 index, usable directly against the strings. liblouis reports these in widechars -
    /// whole characters on a UCS-4 build - which agrees with UTF-16 only for BMP text; the
    /// wrapper translates them. This is not the array passed in, which stays as liblouis wrote it.
    /// </remarks>
    public required int[] OutputPosition { get; set; }

    /// <summary>
    /// For each char of <see cref="Output"/>, the index into the input it came from. One entry per
    /// char, so <c>InputPosition.Length</c> equals <c>Output.Length</c>.
    /// </summary>
    /// <remarks>
    /// A UTF-16 index, on the same terms as <see cref="OutputPosition"/>. Values always address
    /// the start of a character, never the trailing half of a surrogate pair.
    /// </remarks>
    public required int[] InputPosition { get; set; }

    /// <summary>
    /// Where the cursor ended up, as an index into <see cref="Output"/>. Negative when the
    /// translation was given no cursor.
    /// </summary>
    /// <remarks>
    /// A cursor at the end of the input - its length - comes back at the end of the output, its
    /// length, so text appended there stays after the translation.
    /// </remarks>
    public required int CursorPosition { get; set; }

    /// <summary>
    /// Per output cell, whether liblouis reported the cell as containing dot 7 or dot 8.
    /// <see langword="null"/> when the translation ran without a formtype array, because liblouis
    /// only computes this when one is supplied.
    /// </summary>
    /// <remarks>
    /// This is the write-back half of the native typeform parameter. liblouis writes it per
    /// *output* cell, which is why it cannot go into the caller's input-sized formtype array -
    /// that write is exactly the buffer overrun the wrapper exists to prevent. Forward
    /// translation only: a back-translation writes emphasis into the buffer instead, see
    /// <see cref="OutputTypeForm"/>, and leaves this null.
    /// </remarks>
    public bool[]? OutputDots78 { get; set; }

    /// <summary>
    /// For each char of <see cref="Output"/>, the emphasis a back-translation found on it: the
    /// <see cref="TypeForm"/> bits of the emphasis indicators that applied to that character.
    /// One entry per char, so <c>OutputTypeForm.Length</c> equals <c>Output.Length</c>.
    /// <see langword="null"/> for a forward translation, and for a back-translation run without a
    /// formtype array, because liblouis only records emphasis when one is supplied.
    /// </summary>
    /// <remarks>
    /// The write-back half of the native typeform parameter on back-translation. liblouis writes
    /// it per widechar of output; the wrapper indexes it by UTF-16 char, like
    /// <see cref="InputPosition"/>, so both halves of a surrogate pair carry the same value.
    ///
    /// An emphasis class is the bit of its position among the classes the table declares: the
    /// first is <see cref="TypeForm.Italic"/>, the second <see cref="TypeForm.Underline"/>, the
    /// third <see cref="TypeForm.Bold"/>, and so on up to <see cref="TypeForm.Emph10"/>. Which
    /// class a bit stands for therefore depends on the table.
    ///
    /// Passing a formtype array to a back-translation is not neutral: liblouis only matches its
    /// emphasis indicator rules when one is supplied, so <see cref="Output"/> can differ with and
    /// without it. The values passed in are not read; liblouis clears the buffer first.
    /// </remarks>
    public TypeForm[]? OutputTypeForm { get; set; }
}
