using System.Globalization;
using System.Numerics;

namespace MineraScope
{
    // 261205Codex: チャネル列またはエネルギー列を持つCSVを、ファイル順のカウントへ読み込む。
    internal static class SpectrumCsvReader
    {
        internal const string DisplayedFormat = "MineraScope Displayed Spectrum CSV";

        public static bool IsCsvFile(string path) => Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase);

        // 261205Codex: 形式の識別に限り、別プロセスが書き込み中でも先頭行を読めるようにする。
        public static bool HasSpectrumSignature(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string? first = ReadNonblankLine(reader);
            return HasHeader(first, "#FORMAT", DisplayedFormat)
                || EnergyScaleToEv(first).HasValue
                || (TryReadPoint<float>(first, out double channel, out _) && channel == 1);
        }

        // 261205Codex: メタデータとデータ行の読込を分け、末尾の検査を通ったデータだけを返す。
        public static SpectrumCsvData<T>? Read<T>(string path, bool includeAxis = false)
            where T : IFloatingPointIeee754<T>
        {
            using var reader = new StreamReader(path);
            string? line = ReadNonblankLine(reader);
            bool hasSpectrumMarkers = HasHeader(line, "#FORMAT", DisplayedFormat);
            if (hasSpectrumMarkers)
                line = ReadDisplayedColumnHeader(reader);

            double? energyScale = EnergyScaleToEv(line);
            if (hasSpectrumMarkers && !energyScale.HasValue)
                return null;
            if (energyScale.HasValue)
                line = ReadNonblankLine(reader);

            var intensities = new List<T>();
            List<double>? energiesEv = includeAxis && energyScale.HasValue ? [] : null;
            for (; line is not null; line = ReadNonblankLine(reader))
            {
                if (hasSpectrumMarkers && HasHeader(line, "#ENDOFDATA", ""))
                    break;

                if (!TryReadPoint<T>(line, out double coordinate, out T count))
                    return null;
                if (energyScale is double scale)
                {
                    double energyEv = coordinate * scale;
                    if (!double.IsFinite(energyEv))
                        return null;
                    energiesEv?.Add(energyEv);
                }
                else if (coordinate != intensities.Count + 1)
                    return null;

                intensities.Add(count);
            }

            if (intensities.Count == 0 || (hasSpectrumMarkers && (line is null || ReadNonblankLine(reader) is not null)))
                return null;

            return new(intensities.ToArray(), energiesEv?.ToArray());
        }

        // 261205Codex: マップ分析CSVでは #SPECTRUM の次に列見出しがある。
        private static string? ReadDisplayedColumnHeader(StreamReader reader)
        {
            while (ReadNonblankLine(reader) is string line && line.StartsWith('#'))
            {
                if (HasHeader(line, "#SPECTRUM", ""))
                    return ReadNonblankLine(reader);
            }
            return null;
        }

        private static string? ReadNonblankLine(StreamReader reader)
        {
            while (reader.ReadLine() is string line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    return line.Trim();
            }
            return null;
        }

        private static bool HasHeader(string? line, string key, string value)
        {
            ReadOnlySpan<char> text = line.AsSpan();
            int colon = text.IndexOf(':');
            return colon >= 0 && text[..colon].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)
                && text[(colon + 1)..].Trim().Equals(value, StringComparison.OrdinalIgnoreCase);
        }

        private static double? EnergyScaleToEv(string? line)
        {
            ReadOnlySpan<char> text = line.AsSpan();
            int comma = text.IndexOf(',');
            if (comma < 0 || !text[(comma + 1)..].Trim().Equals("Counts", StringComparison.OrdinalIgnoreCase))
                return null;

            ReadOnlySpan<char> header = text[..comma].Trim();
            if (header.Equals("Energy (eV)", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (header.Equals("Energy (keV)", StringComparison.OrdinalIgnoreCase))
                return 1000;
            return null;
        }

        private static bool TryReadPoint<T>(string? line, out double coordinate, out T count)
            where T : IFloatingPointIeee754<T>
        {
            coordinate = default;
            count = T.Zero;
            ReadOnlySpan<char> text = line.AsSpan();
            int comma = text.IndexOf(',');
            return comma >= 0
                && double.TryParse(text[..comma], NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate)
                && double.IsFinite(coordinate)
                && T.TryParse(text[(comma + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out count!)
                && T.IsFinite(count);
        }
    }

    // 261205Codex: ヘッダーがない実測CSVはエネルギー値を持たず、表示用の軸は呼び出し元で決める。
    internal sealed record SpectrumCsvData<T>(T[] Intensities, double[]? EnergiesEv);
}
