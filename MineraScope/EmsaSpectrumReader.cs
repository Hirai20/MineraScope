using System.Globalization;
using System.IO;
using System.Numerics;

namespace MineraScope
{
    // 261202Codex: ISO 22029 の Y / XY と、従来の1行1強度のテキストを同じ処理で読む。
    internal static class EmsaSpectrumReader
    {
        private enum DataType { Y, XY }

        // 261202Codex: 区切りのない入力、データ区間内、終端後を一つの状態で表す。
        private enum FileSection { Unframed, Spectrum, Ended }

        // 261203Codex: TXT の判定と実際の読込の両方で、EMSA の識別ヘッダーを確認する。
        public static bool HasFormatHeader(string filePath)
        {
            using var reader = new StreamReader(filePath);
            return IsFormatHeader(reader.ReadLine().AsSpan());
        }

        private static bool IsFormatHeader(ReadOnlySpan<char> line)
        {
            SplitHeader(line, out var key, out var value);
            return key.Equals("#FORMAT", StringComparison.OrdinalIgnoreCase)
                && value.Equals("EMSA/MAS Spectral Data File", StringComparison.OrdinalIgnoreCase);
        }

        // 261202Codex: ファイル順の強度を保持し、グラフが必要な場合に限って XY の座標も保存する。
        public static EmsaSpectrum<T>? Read<T>(string filePath, bool includeAxis = false)
            where T : IFloatingPointIeee754<T>
        {
            var intensities = new List<T>();
            List<double>? coordinates = null;
            DataType? dataType = null;
            int? columns = null;
            double? offset = null;
            double channelOffset = 0;
            double step = 1;
            // 261202Codex: 従来の1列形式はデータ区間のマーカーなしでも読める。
            FileSection section = FileSection.Unframed;

            // 261203Codex: 収集時に開けなかった TXT も、処理時に同じヘッダー条件を適用する。
            using var reader = new StreamReader(filePath);
            if (filePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                && !IsFormatHeader(reader.ReadLine().AsSpan()))
                return null;

            string? sourceLine;
            while ((sourceLine = reader.ReadLine()) is not null)
            {
                ReadOnlySpan<char> line = sourceLine.AsSpan().Trim();
                if (line.IsEmpty)
                    continue;

                if (line[0] != '#')
                {
                    int maxPoints = dataType is null ? 1 : columns ?? int.MaxValue;
                    if (section == FileSection.Ended || !ReadDataLine(line, dataType == DataType.XY, maxPoints, intensities, coordinates))
                        return null;
                    continue;
                }

                // 261202Codex: データ区間に入るまで形式と列数の宣言を読める。
                SplitHeader(line, out var key, out var value);
                bool inHeader = section == FileSection.Unframed && intensities.Count == 0;
                switch (key.ToString().ToUpperInvariant())
                {
                    case "#DATATYPE":
                        if (!inHeader || dataType.HasValue)
                            return null;
                        if (value.Equals("Y", StringComparison.OrdinalIgnoreCase))
                            dataType = DataType.Y;
                        else if (value.Equals("XY", StringComparison.OrdinalIgnoreCase))
                        {
                            dataType = DataType.XY;
                            if (includeAxis)
                                coordinates = new List<double>();
                        }
                        else
                            return null;
                        break;
                    case "#NCOLUMNS":
                        // 261202Codex: JEOL の "1." も含め、列数は正の整数として読む。
                        if (!inHeader || columns.HasValue ||
                            !int.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out int columnCount) ||
                            columnCount <= 0)
                            return null;
                        columns = columnCount;
                        break;
                    case "#SPECTRUM":
                        if (!inHeader)
                            return null;
                        section = FileSection.Spectrum;
                        break;
                    case "#ENDOFDATA":
                        if (section != FileSection.Spectrum)
                            return null;
                        section = FileSection.Ended;
                        break;
                    case "#OFFSET" when inHeader && includeAxis:
                        if (TryReadFiniteDouble(value, out double parsedOffset))
                            offset = parsedOffset;
                        break;
                    case "#CHOFFSET" when inHeader && includeAxis:
                        if (TryReadFiniteDouble(value, out double parsedChannelOffset))
                            channelOffset = parsedChannelOffset;
                        break;
                    case "#XPERCHAN" when inHeader && includeAxis:
                        if (TryReadFiniteDouble(value, out double parsedStep))
                            step = parsedStep;
                        break;
                }
            }

            // 261202Codex: 実測入力の点数は #NPOINTS ではなく、実際に読んだ強度の数を使う。
            if (intensities.Count == 0 || section == FileSection.Spectrum)
                return null;

            return new EmsaSpectrum<T>(intensities.ToArray(), coordinates?.ToArray(), offset ?? -channelOffset * step, step);
        }

        // 261202Codex: コロンのないマーカーも扱い、値部分の前後にある空白を取り除く。
        private static void SplitHeader(ReadOnlySpan<char> line, out ReadOnlySpan<char> key, out ReadOnlySpan<char> value)
        {
            int colon = line.IndexOf(':');
            key = (colon < 0 ? line : line[..colon]).Trim();
            value = colon < 0 ? [] : line[(colon + 1)..].Trim();
        }

        // 261202Codex: 行内で区切られた点を数え、XY のエネルギーと強度の組が不完全ならファイルを拒否する。
        private static bool ReadDataLine<T>(
            ReadOnlySpan<char> line, bool paired, int maxPoints, List<T> intensities, List<double>? coordinates)
            where T : IFloatingPointIeee754<T>
        {
            double coordinate = 0;
            int points = 0;
            bool needsIntensity = false;
            foreach (Range range in line.SplitAny(", "))
            {
                ReadOnlySpan<char> value = line[range].Trim();
                if (value.IsEmpty)
                    continue;

                if (paired && !needsIntensity)
                {
                    if (!TryReadFiniteDouble(value, out coordinate))
                        return false;
                    needsIntensity = true;
                    continue;
                }

                if (++points > maxPoints ||
                    !T.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var intensity) ||
                    !T.IsFinite(intensity))
                    return false;

                intensities.Add(intensity);
                coordinates?.Add(coordinate);
                needsIntensity = false;
            }

            return points > 0 && !needsIntensity;
        }

        private static bool TryReadFiniteDouble(ReadOnlySpan<char> value, out double number) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && double.IsFinite(number);
    }

    // 261202Codex: XY の軸は実データを使い、Y の軸はヘッダーから求める。
    internal sealed record EmsaSpectrum<T>(T[] Intensities, double[]? Coordinates, double Offset, double Step)
    {
        public double CoordinateAt(int channel) => Coordinates is null ? Offset + channel * Step : Coordinates[channel];
    }
}
