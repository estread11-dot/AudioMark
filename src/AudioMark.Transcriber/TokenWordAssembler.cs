namespace AudioMark.Transcriber;

/// <summary>
/// Слова из токенов распознавателя (sherpa-onnx: токен с пробелом в начале открывает слово, остальные — продолжение).
/// Время токена — момент его появления (кадр 80 мс у Parakeet); длительности нет (Durations обёртки .NET неверные,
/// этап 9), поэтому конец слова — начало следующего, но не дальше оценки по длине последнего токена.
/// </summary>
public static class TokenWordAssembler
{
    /// <summary>Минимальная длительность последнего токена слова, мс.</summary>
    public const int MinTokenMs = 80;

    /// <summary>Оценка длительности на символ последнего токена, мс.</summary>
    public const int MsPerChar = 70;

    /// <param name="timestampsSec">Время токенов от начала куска, сек.</param>
    /// <param name="offsetMs">Начало куска от начала ролика.</param>
    /// <param name="chunkEndMs">Конец куска от начала ролика — слова не выходят за него.</param>
    public static IReadOnlyList<TranscribedWord> Assemble(
        IReadOnlyList<string> tokens, IReadOnlyList<float> timestampsSec, long offsetMs, long chunkEndMs)
    {
        var raw = new List<(long Start, long LastTokenStart, string LastToken, System.Text.StringBuilder Text)>();
        var count = Math.Min(tokens.Count, timestampsSec.Count);
        var pendingSpace = false;
        for (var i = 0; i < count; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
                continue;
            var at = offsetMs + (long)Math.Round(timestampsSec[i] * 1000);
            var text = token.Trim();
            if (text.Length == 0)
            {
                // Пробел отдельным токеном (GigaAM, у Parakeet — перед цифрами): следующий токен начинает слово.
                pendingSpace = true;
                continue;
            }

            var startsWord = raw.Count == 0 || char.IsWhiteSpace(token[0]) || pendingSpace;
            pendingSpace = false;

            if (startsWord && !IsPunctuationOnly(text))
            {
                raw.Add((at, at, text, new System.Text.StringBuilder(text)));
            }
            else if (raw.Count == 0)
            {
                raw.Add((at, at, text, new System.Text.StringBuilder(text)));
            }
            else
            {
                var last = raw[^1];
                // Знак препинания отдельным «словом» («—», «...») приклеивается к предыдущему слову через пробел,
                // остальное — продолжение слова.
                last.Text.Append(startsWord ? " " + text : text);
                raw[^1] = (last.Start, IsPunctuationOnly(text) ? last.LastTokenStart : at,
                    IsPunctuationOnly(text) ? last.LastToken : text, last.Text);
            }
        }

        var words = new List<TranscribedWord>(raw.Count);
        for (var i = 0; i < raw.Count; i++)
        {
            var w = raw[i];
            var estimatedEnd = w.LastTokenStart + Math.Max(MinTokenMs, w.LastToken.Length * MsPerChar);
            var limit = i + 1 < raw.Count ? raw[i + 1].Start : chunkEndMs;
            var end = Math.Max(w.Start + 1, Math.Min(estimatedEnd, Math.Max(limit, w.Start + 1)));
            words.Add(new TranscribedWord(w.Start, end, w.Text.ToString()));
        }

        return words;
    }

    private static bool IsPunctuationOnly(string text) => text.All(c => char.IsPunctuation(c) || char.IsSymbol(c));
}
