using System.Text;

namespace iLearn.Models;

public sealed record SubtitleCue(double Start, double End, string Text)
{
    public bool StartsParagraph { get; init; } = true;
    public string TimeLabel => TimeSpan.FromSeconds(Start).ToString(Start >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss");
}

public sealed class SubtitleParagraph
{
    public IReadOnlyList<SubtitleCue> Sentences { get; }
    public SubtitleCue First => Sentences[0];
    public string Text { get; }
    private readonly int[] _offsets;

    public SubtitleParagraph(IReadOnlyList<SubtitleCue> sentences)
    {
        Sentences = sentences;
        _offsets = new int[sentences.Count];
        var text = new StringBuilder();
        for (var i = 0; i < sentences.Count; i++)
        {
            var sentence = sentences[i].Text.ReplaceLineEndings(" ").Trim();
            if (text.Length > 0 && sentence.Length > 0 && char.IsAsciiLetterOrDigit(text[^1]) &&
                char.IsAsciiLetterOrDigit(sentence[0])) text.Append(' ');
            _offsets[i] = text.Length;
            text.Append(sentence);
        }
        Text = text.ToString();
    }

    public SubtitleCue? At(int character)
    {
        if ((uint)character >= Text.Length) return null;
        var index = Array.BinarySearch(_offsets, character);
        return Sentences[index < 0 ? ~index - 1 : index];
    }

    public (int Start, int Length) Range(SubtitleCue sentence)
    {
        for (var i = 0; i < Sentences.Count; i++)
            if (ReferenceEquals(Sentences[i], sentence))
                return (_offsets[i], (i + 1 < _offsets.Length ? _offsets[i + 1] : Text.Length) - _offsets[i]);
        return (0, 0);
    }
}
