#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;

namespace ShareX
{
    public sealed class OCRTextRegion
    {
        public PointF[] Points { get; }
        public RectangleF Bounds { get; }
        public string Text { get; }
        public float Score { get; }
        public bool IsRtl { get; }

        public OCRTextRegion(PointF[] points, string text, float score = 1f, bool isRtl = false)
        {
            if (points == null || points.Length == 0)
            {
                Points = Array.Empty<PointF>();
                Bounds = RectangleF.Empty;
            }
            else
            {
                Points = (PointF[])points.Clone();
                Bounds = ComputeBounds(Points);
            }

            Text = text ?? "";
            Score = score;
            IsRtl = isRtl;
        }

        public OCRTextRegion(RectangleF bounds, string text, float score = 1f, bool isRtl = false)
            : this(new[]
            {
                new PointF(bounds.Left, bounds.Top),
                new PointF(bounds.Right, bounds.Top),
                new PointF(bounds.Right, bounds.Bottom),
                new PointF(bounds.Left, bounds.Bottom)
            }, text, score, isRtl)
        {
        }

        private static RectangleF ComputeBounds(PointF[] pts)
        {
            float minX = pts[0].X;
            float minY = pts[0].Y;
            float maxX = pts[0].X;
            float maxY = pts[0].Y;

            for (int i = 1; i < pts.Length; i++)
            {
                if (pts[i].X < minX) minX = pts[i].X;
                if (pts[i].Y < minY) minY = pts[i].Y;
                if (pts[i].X > maxX) maxX = pts[i].X;
                if (pts[i].Y > maxY) maxY = pts[i].Y;
            }

            return RectangleF.FromLTRB(minX, minY, maxX, maxY);
        }
    }

    public sealed class OCRTextLine
    {
        public string Text { get; }
        public RectangleF Bounds { get; }
        public float Height { get; }
        public bool StartsParagraph { get; }
        public IReadOnlyList<OCRTextRegion> Regions { get; }

        public OCRTextLine(string text, RectangleF bounds, float height, bool startsParagraph, IReadOnlyList<OCRTextRegion> regions)
        {
            Text = text ?? "";
            Bounds = bounds;
            Height = height;
            StartsParagraph = startsParagraph;
            Regions = regions ?? Array.Empty<OCRTextRegion>();
        }
    }

    public sealed class OCRResult
    {
        public const float DefaultMinScore = 0.5f;

        private const float SameLineOverlap = 0.5f;
        private const float DefaultLineGap = 0.35f;
        private const float ParagraphGapMargin = 0.35f;
        private const float ParagraphHeightRatio = 1.6f;
        private const float ColumnGapHeightFactor = 3.5f;

        public IReadOnlyList<OCRTextRegion> Regions { get; }
        public IReadOnlyList<OCRTextLine> Lines { get; }
        public string EngineDisplayName { get; }
        public long ElapsedMilliseconds { get; }
        public string Notice { get; }

        public OCRResult(
            IReadOnlyList<OCRTextRegion> regions,
            string engineDisplayName = "",
            long elapsedMilliseconds = 0,
            string notice = null,
            float minScore = 0f)
        {
            List<OCRTextRegion> filtered = new List<OCRTextRegion>();

            if (regions != null)
            {
                foreach (OCRTextRegion region in regions)
                {
                    if (region == null) continue;
                    string trimmed = region.Text?.Trim();
                    if (string.IsNullOrEmpty(trimmed) || region.Score < minScore) continue;

                    if (!string.Equals(trimmed, region.Text, StringComparison.Ordinal))
                    {
                        filtered.Add(new OCRTextRegion(region.Points, trimmed, region.Score, region.IsRtl));
                    }
                    else
                    {
                        filtered.Add(region);
                    }
                }
            }

            Lines = GroupLines(filtered);
            Regions = Lines.SelectMany(l => l.Regions).ToList();
            EngineDisplayName = engineDisplayName ?? "";
            ElapsedMilliseconds = elapsedMilliseconds;
            Notice = notice ?? "";
        }

        public static OCRResult Empty(string engineDisplayName = "", long elapsedMilliseconds = 0, string notice = null)
        {
            return new OCRResult(Array.Empty<OCRTextRegion>(), engineDisplayName, elapsedMilliseconds, notice);
        }

        public string GetText(bool singleLine = false, bool separateParagraphs = true)
        {
            if (Lines.Count == 0)
            {
                return "";
            }

            if (singleLine)
            {
                StringBuilder single = new StringBuilder();

                for (int i = 0; i < Lines.Count; i++)
                {
                    string lineText = Lines[i].Text;
                    if (string.IsNullOrEmpty(lineText)) continue;

                    if (single.Length > 0 && NeedsSpaceBetween(single[single.Length - 1], lineText[0]))
                    {
                        single.Append(' ');
                    }

                    single.Append(lineText);
                }

                return single.ToString();
            }

            StringBuilder text = new StringBuilder();

            foreach (OCRTextLine line in Lines)
            {
                if (text.Length > 0)
                {
                    text.Append(Environment.NewLine);

                    if (separateParagraphs && line.StartsParagraph)
                    {
                        text.Append(Environment.NewLine);
                    }
                }

                text.Append(line.Text);
            }

            return text.ToString();
        }

        public string FormatSelectedRegions(IEnumerable<OCRTextRegion> selectedRegions, bool singleLine = false, bool separateParagraphs = true)
        {
            if (selectedRegions == null)
            {
                return "";
            }

            HashSet<OCRTextRegion> chosen = new HashSet<OCRTextRegion>(selectedRegions);
            if (chosen.Count == 0)
            {
                return "";
            }

            List<OCRTextRegion> ordered = Regions.Where(r => chosen.Contains(r)).ToList();
            OCRResult subset = new OCRResult(ordered, EngineDisplayName, ElapsedMilliseconds);
            return subset.GetText(singleLine, separateParagraphs);
        }

        public override string ToString() => GetText();

        private static List<OCRTextLine> GroupLines(List<OCRTextRegion> regions)
        {
            if (regions.Count == 0)
            {
                return new List<OCRTextLine>();
            }

            List<List<OCRTextRegion>> rawRows = new List<List<OCRTextRegion>>();

            foreach (OCRTextRegion region in regions.OrderBy(GetMidY).ThenBy(r => r.Bounds.Left))
            {
                List<OCRTextRegion> matchingRow = null;
                float bestOverlap = 0f;

                for (int i = rawRows.Count - 1; i >= 0; i--)
                {
                    float overlap = ComputeRowOverlap(rawRows[i], region);
                    if (overlap >= SameLineOverlap && overlap > bestOverlap)
                    {
                        bestOverlap = overlap;
                        matchingRow = rawRows[i];
                    }
                }

                if (matchingRow != null)
                {
                    matchingRow.Add(region);
                }
                else
                {
                    rawRows.Add(new List<OCRTextRegion> { region });
                }
            }

            List<List<OCRTextRegion>> lineGroups = new List<List<OCRTextRegion>>();

            foreach (List<OCRTextRegion> row in rawRows)
            {
                List<OCRTextRegion> sortedRow = row.OrderBy(r => r.Bounds.Left).ToList();
                List<OCRTextRegion> currentSegment = new List<OCRTextRegion> { sortedRow[0] };

                for (int i = 1; i < sortedRow.Count; i++)
                {
                    OCRTextRegion prev = sortedRow[i - 1];
                    OCRTextRegion next = sortedRow[i];
                    float refHeight = Math.Max(1f, Math.Max(prev.Bounds.Height, next.Bounds.Height));
                    float horizontalGap = next.Bounds.Left - prev.Bounds.Right;

                    if (horizontalGap > Math.Max(ColumnGapHeightFactor * refHeight, 60f))
                    {
                        lineGroups.Add(currentSegment);
                        currentSegment = new List<OCRTextRegion> { next };
                    }
                    else
                    {
                        currentSegment.Add(next);
                    }
                }

                lineGroups.Add(currentSegment);
            }

            List<OCRTextLine> ungroupedLines = lineGroups.Select(CreateLine).ToList();
            List<OCRTextLine> orderedLines = OrderBlocksForReading(ungroupedLines);
            return MarkParagraphs(orderedLines);
        }

        private static List<OCRTextLine> OrderBlocksForReading(List<OCRTextLine> lines)
        {
            if (lines.Count <= 2)
            {
                return lines.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left).ToList();
            }

            // First separate lines that are side-by-side with another line from full-width/spanning lines.
            // Process vertically in horizontal bands: spanning lines stay in top-to-bottom order and split
            // the document so a heading spanning two columns never merges those columns together.
            List<OCRTextLine> sortedByTop = lines.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left).ToList();
            List<OCRTextLine> result = new List<OCRTextLine>(lines.Count);
            List<OCRTextLine> currentBand = new List<OCRTextLine>();

            foreach (OCRTextLine line in sortedByTop)
            {
                if (IsSpanningLine(line, sortedByTop))
                {
                    FlushBand(currentBand, result);
                    currentBand.Clear();
                    result.Add(line);
                }
                else
                {
                    currentBand.Add(line);
                }
            }

            FlushBand(currentBand, result);
            return result;
        }

        private static bool IsSpanningLine(OCRTextLine candidate, List<OCRTextLine> allLines)
        {
            // A line is a spanning heading/footer if it does NOT sit side-by-side with any other line
            // AND it horizontally overlaps two or more other lines that do not overlap each other.
            foreach (OCRTextLine other in allLines)
            {
                if (ReferenceEquals(candidate, other)) continue;
                if (!OverlapsHorizontally(candidate, other) && OverlapsVertically(candidate, other))
                {
                    return false;
                }
            }

            List<OCRTextLine> overlapped = allLines
                .Where(other => !ReferenceEquals(candidate, other) && OverlapsHorizontally(candidate, other))
                .ToList();

            for (int i = 0; i < overlapped.Count; i++)
            {
                for (int j = i + 1; j < overlapped.Count; j++)
                {
                    if (!OverlapsHorizontally(overlapped[i], overlapped[j]))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static void FlushBand(List<OCRTextLine> band, List<OCRTextLine> output)
        {
            if (band.Count == 0) return;

            bool hasSideBySide = false;
            for (int i = 0; i < band.Count && !hasSideBySide; i++)
            {
                for (int j = i + 1; j < band.Count; j++)
                {
                    if (!OverlapsHorizontally(band[i], band[j]) && OverlapsVertically(band[i], band[j]))
                    {
                        hasSideBySide = true;
                        break;
                    }
                }
            }

            if (!hasSideBySide)
            {
                output.AddRange(band.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left));
                return;
            }

            List<OCRTextLine> byLeft = band.OrderBy(l => l.Bounds.Left).ThenBy(l => l.Bounds.Top).ToList();
            List<List<OCRTextLine>> columns = new List<List<OCRTextLine>>();
            List<float> columnMaxRights = new List<float>();

            foreach (OCRTextLine line in byLeft)
            {
                int targetCol = -1;
                for (int c = 0; c < columns.Count; c++)
                {
                    if (line.Bounds.Left < columnMaxRights[c])
                    {
                        targetCol = c;
                        break;
                    }
                }

                if (targetCol >= 0)
                {
                    columns[targetCol].Add(line);
                    if (line.Bounds.Right > columnMaxRights[targetCol])
                    {
                        columnMaxRights[targetCol] = line.Bounds.Right;
                    }
                }
                else
                {
                    columns.Add(new List<OCRTextLine> { line });
                    columnMaxRights.Add(line.Bounds.Right);
                }
            }

            if (columns.Count >= 2 && columns.Any(c => c.Count >= 2))
            {
                int rtlCount = band.Count(l => l.Regions.Count > 0 && l.Regions.All(r => r.IsRtl));
                bool isRtlBand = rtlCount > band.Count / 2;

                IEnumerable<List<OCRTextLine>> orderedColumns = isRtlBand
                    ? columns.AsEnumerable().Reverse()
                    : columns;

                foreach (List<OCRTextLine> column in orderedColumns)
                {
                    output.AddRange(column.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left));
                }
                return;
            }

            output.AddRange(band.OrderBy(l => l.Bounds.Top).ThenBy(l => l.Bounds.Left));
        }

        private static float ComputeRowOverlap(List<OCRTextRegion> row, OCRTextRegion candidate)
        {
            float rowTop = row.Min(r => r.Bounds.Top);
            float rowBottom = row.Max(r => r.Bounds.Bottom);
            float overlap = Math.Min(rowBottom, candidate.Bounds.Bottom) - Math.Max(rowTop, candidate.Bounds.Top);
            if (overlap <= 0f) return 0f;

            float minHeight = Math.Min(rowBottom - rowTop, candidate.Bounds.Height);
            if (minHeight <= 0f) return 0f;

            return overlap / minHeight;
        }

        private static OCRTextLine CreateLine(List<OCRTextRegion> group)
        {
            bool allRtl = group.All(r => r.IsRtl);
            List<OCRTextRegion> ordered = allRtl
                ? group.OrderByDescending(r => r.Bounds.Right).ToList()
                : group.OrderBy(r => r.Bounds.Left).ToList();

            RectangleF bounds = ordered[0].Bounds;
            for (int i = 1; i < ordered.Count; i++)
            {
                bounds = RectangleF.Union(bounds, ordered[i].Bounds);
            }

            float height = Math.Max(1f, Median(ordered.Select(r => Math.Max(1f, r.Bounds.Height))));
            string text = JoinRegionsText(ordered, height, allRtl);

            return new OCRTextLine(text, bounds, height, false, ordered);
        }

        private static string JoinRegionsText(List<OCRTextRegion> ordered, float lineHeight, bool isRtl)
        {
            if (ordered.Count == 1)
            {
                return ordered[0].Text;
            }

            StringBuilder sb = new StringBuilder();

            for (int i = 0; i < ordered.Count; i++)
            {
                string piece = ordered[i].Text;
                if (string.IsNullOrEmpty(piece)) continue;

                if (sb.Length > 0)
                {
                    OCRTextRegion prev = ordered[i - 1];
                    OCRTextRegion curr = ordered[i];
                    float gap = isRtl
                        ? prev.Bounds.Left - curr.Bounds.Right
                        : curr.Bounds.Left - prev.Bounds.Right;

                    char lastChar = sb[sb.Length - 1];
                    char nextChar = piece[0];

                    bool wideGap = gap > lineHeight * 0.5f;
                    if (wideGap || NeedsSpaceBetween(lastChar, nextChar))
                    {
                        sb.Append(' ');
                    }
                }

                sb.Append(piece);
            }

            return sb.ToString();
        }

        private static bool NeedsSpaceBetween(char prev, char next)
        {
            if (char.IsWhiteSpace(prev) || char.IsWhiteSpace(next))
            {
                return false;
            }

            if (IsCjkChar(prev) && IsCjkChar(next))
            {
                return false;
            }

            return true;
        }

        private static bool IsCjkChar(char c)
        {
            return (c >= '\u3000' && c <= '\u30FF') || // CJK symbols, Hiragana, Katakana
                   (c >= '\u3400' && c <= '\u4DBF') || // CJK Extension A
                   (c >= '\u4E00' && c <= '\u9FFF') || // CJK Unified Ideographs
                   (c >= '\uF900' && c <= '\uFAFF') || // CJK Compatibility Ideographs
                   (c >= '\uFF00' && c <= '\uFF60');   // Fullwidth punctuation/forms
        }

        private static List<OCRTextLine> MarkParagraphs(List<OCRTextLine> lines)
        {
            if (lines.Count == 0)
            {
                return lines;
            }

            float normalGap = EstimateNormalLineGap(lines);
            List<OCRTextLine> marked = new List<OCRTextLine>(lines.Count)
            {
                new OCRTextLine(lines[0].Text, lines[0].Bounds, lines[0].Height, false, lines[0].Regions)
            };

            for (int i = 1; i < lines.Count; i++)
            {
                OCRTextLine prev = lines[i - 1];
                OCRTextLine curr = lines[i];

                bool startsParagraph = false;

                if (!OverlapsHorizontally(prev, curr))
                {
                    startsParagraph = true;
                }
                else
                {
                    float minHeight = Math.Max(1f, Math.Min(prev.Height, curr.Height));
                    float maxHeight = Math.Max(prev.Height, curr.Height);
                    float gap = curr.Bounds.Top - prev.Bounds.Bottom;
                    float normalizedGap = gap / minHeight;
                    float threshold = Math.Max(2f * normalGap, normalGap + ParagraphGapMargin);

                    if (normalizedGap > threshold || (maxHeight / minHeight) >= ParagraphHeightRatio || gap < -minHeight * 0.5f)
                    {
                        startsParagraph = true;
                    }
                }

                marked.Add(new OCRTextLine(curr.Text, curr.Bounds, curr.Height, startsParagraph, curr.Regions));
            }

            return marked;
        }

        private static float EstimateNormalLineGap(List<OCRTextLine> lines)
        {
            List<float> gaps = new List<float>();

            for (int i = 1; i < lines.Count; i++)
            {
                OCRTextLine prev = lines[i - 1];
                OCRTextLine curr = lines[i];

                if (!OverlapsHorizontally(prev, curr)) continue;

                float minHeight = Math.Max(1f, Math.Min(prev.Height, curr.Height));
                float maxHeight = Math.Max(prev.Height, curr.Height);
                if (maxHeight / minHeight >= ParagraphHeightRatio) continue;

                float gap = curr.Bounds.Top - prev.Bounds.Bottom;
                if (gap >= 0f)
                {
                    gaps.Add(gap / minHeight);
                }
            }

            if (gaps.Count < 2)
            {
                return DefaultLineGap;
            }

            gaps.Sort();
            return gaps[(gaps.Count - 1) / 4];
        }

        private static bool OverlapsHorizontally(OCRTextLine a, OCRTextLine b)
        {
            return Math.Min(a.Bounds.Right, b.Bounds.Right) > Math.Max(a.Bounds.Left, b.Bounds.Left);
        }

        private static bool OverlapsVertically(OCRTextLine a, OCRTextLine b)
        {
            float overlap = Math.Min(a.Bounds.Bottom, b.Bounds.Bottom) - Math.Max(a.Bounds.Top, b.Bounds.Top);
            float minHeight = Math.Min(a.Bounds.Height, b.Bounds.Height);
            return minHeight > 0f && overlap >= minHeight * 0.3f;
        }

        private static float GetMidY(OCRTextRegion region)
        {
            return (region.Bounds.Top + region.Bounds.Bottom) * 0.5f;
        }

        private static float Median(IEnumerable<float> values)
        {
            List<float> sorted = values.OrderBy(v => v).ToList();
            if (sorted.Count == 0) return 1f;
            int middle = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) * 0.5f;
        }
    }
}
