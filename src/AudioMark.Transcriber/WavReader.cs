namespace AudioMark.Transcriber;

/// <summary>Чтение WAV 16 кГц моно PCM 16 бит (так его готовит ffmpeg в приложении).</summary>
internal static class WavReader
{
    public const int SampleRate = 16000;

    public static float[] Read(string path)
    {
        var b = File.ReadAllBytes(path);
        if (b.Length < 44 || b[0] != 'R' || b[1] != 'I' || b[8] != 'W')
            throw new InvalidDataException("Не WAV-файл: " + path);

        int pos = 12, dataOff = -1, dataLen = 0, channels = 0, rate = 0, bits = 0;
        while (pos + 8 <= b.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(b, pos, 4);
            var len = BitConverter.ToInt32(b, pos + 4);
            if (id == "fmt ")
            {
                channels = BitConverter.ToInt16(b, pos + 10);
                rate = BitConverter.ToInt32(b, pos + 12);
                bits = BitConverter.ToInt16(b, pos + 22);
            }
            else if (id == "data")
            {
                dataOff = pos + 8;
                dataLen = Math.Min(len, b.Length - dataOff);
                break;
            }

            pos += 8 + len + (len & 1);
        }

        if (dataOff < 0 || channels != 1 || rate != SampleRate || bits != 16)
            throw new InvalidDataException($"Нужен WAV 16 кГц моно 16 бит, а файл: {rate} Гц, {channels} кан., {bits} бит");

        var n = dataLen / 2;
        var samples = new float[n];
        for (var i = 0; i < n; i++)
            samples[i] = BitConverter.ToInt16(b, dataOff + 2 * i) / 32768f;
        return samples;
    }
}
