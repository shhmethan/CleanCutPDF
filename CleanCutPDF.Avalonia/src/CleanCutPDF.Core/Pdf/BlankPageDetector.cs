using CleanCutPDF.Core.Models;

namespace CleanCutPDF.Core.Pdf;

/// <summary>
/// Decides whether a page is confidently blank (1.x is_blank_page). Pages with
/// four or more letters/digits of text, or any annotation, are always kept.
/// Otherwise a small render is checked for ink, ignoring a thin margin where
/// scanner shadows appear. White paper uses the 1.x rules; colored paper (the
/// back of a duplex-scanned SPLIT HERE sheet) has its own, stricter about small
/// marks. Uncertain pages are kept.
/// </summary>
public sealed class BlankPageDetector(IPdfEngine engine)
{
    private const double RenderScale = 0.35;
    private const int MaxWidth = 240;
    private const int MaxHeight = 320;

    public async Task<bool> IsBlankAsync(string path, int pageIndex, CancellationToken cancellationToken = default)
    {
        var page = await engine.AnalyzePageAsync(path, pageIndex, PdfWorkPriority.High, cancellationToken);
        if (page.Text.Count(char.IsAsciiLetterOrDigit) >= 4 || page.AnnotationCount > 0)
        {
            return false;
        }

        var scale = Math.Min(RenderScale, Math.Min(MaxWidth / Math.Max(1f, page.WidthPoints), MaxHeight / Math.Max(1f, page.HeightPoints)));
        var width = Math.Max(8, (int)Math.Round(page.WidthPoints * scale));
        var height = Math.Max(8, (int)Math.Round(page.HeightPoints * scale));
        var image = await engine.RenderPageSizedAsync(path, pageIndex, width, height, grayscale: false,
            PdfWorkPriority.High, cancellationToken);
        return LooksBlank(image);
    }

    public static bool LooksBlank(RenderedPage image)
    {
        int left = 0, top = 0, right = image.Width, bottom = image.Height;
        if (image.Width > 20 && image.Height > 20)
        {
            var mx = Math.Max(2, (int)(image.Width * 0.025));
            var my = Math.Max(2, (int)(image.Height * 0.025));
            (left, top, right, bottom) = (mx, my, image.Width - mx, image.Height - my);
        }

        return LooksBlankWhite(image, left, top, right, bottom, out var background)
               || LooksBlankColored(image, left, top, right, bottom, background);
    }

    /// <summary>Untinted paper at least this light is judged by the 1.x (white paper) rules only.</summary>
    private const int WhitePaperLevel = 225;

    private static bool LooksBlankWhite(RenderedPage image, int left, int top, int right, int bottom, out int background)
    {
        background = 255;

        var histogram = new long[256];
        long total = 0;
        SplitDetector.ForEachPixel(image, (x, y, r, g, b) =>
        {
            if (x < left || x >= right || y < top || y >= bottom)
            {
                return;
            }

            histogram[(r * 299 + g * 587 + b * 114) / 1000]++;
            total++;
        });
        if (total == 0)
        {
            return false;
        }

        // Background = the level that 90% of pixels are at or below.
        long cumulative = 0;
        for (var level = 0; level < 256; level++)
        {
            cumulative += histogram[level];
            if (cumulative >= total * 0.90)
            {
                background = level;
                break;
            }
        }

        double Below(int cutoff) => cutoff <= 0 ? 0 : histogram.Take(cutoff).Sum() / (double)total;

        var lightInk = Below(Math.Max(0, background - 12));
        var darkInk = Below(Math.Max(0, background - 35));
        var veryDarkInk = Below(Math.Max(0, background - 70));
        return background >= WhitePaperLevel && lightInk <= 0.012 && darkInk <= 0.003 && veryDarkInk <= 0.001;
    }

    private const int TileSize = 16;

    /// <summary>
    /// A blank sheet of colored paper: one color from edge to edge. Each small
    /// tile is compared with its own middle color, so uneven scanner lighting is
    /// not mistaken for ink, and every tile must be close to the page color, so a
    /// large shape is not mistaken for paper. Marks may be darker or lighter than
    /// the paper. A tile with a cluster of marks (a line of text, a small logo)
    /// means the page has content even when the page as a whole is almost empty.
    /// </summary>
    private static bool LooksBlankColored(RenderedPage image, int left, int top, int right, int bottom, int background)
    {
        var page = Median(image, left, top, right, bottom);
        var tint = Math.Max(page.R, Math.Max(page.G, page.B)) - Math.Min(page.R, Math.Min(page.G, page.B));
        if (background >= WhitePaperLevel && tint < 15)
        {
            return false; // White paper: the 1.x rules have decided. (Pale pink is as light as white, but tinted.)
        }

        if (Math.Max(page.R, Math.Max(page.G, page.B)) < 140)
        {
            return false; // Dark pages (photos, black scans) are never assumed to be paper.
        }

        long total = 0, faint = 0, ink = 0, strong = 0;
        for (var y = top; y < bottom; y += TileSize)
        {
            for (var x = left; x < right; x += TileSize)
            {
                var (tileRight, tileBottom) = (Math.Min(right, x + TileSize), Math.Min(bottom, y + TileSize));
                var tile = Median(image, x, y, tileRight, tileBottom);
                if (Difference(tile, page) > 28)
                {
                    return false;
                }

                var tileInk = 0;
                for (var py = y; py < tileBottom; py++)
                {
                    for (var px = x; px < tileRight; px++)
                    {
                        var difference = Difference(PixelAt(image, px, py), tile);
                        faint += difference > 20 ? 1 : 0;
                        strong += difference > 70 ? 1 : 0;
                        tileInk += difference > 35 ? 1 : 0;
                    }
                }

                var area = (tileRight - x) * (tileBottom - y);
                if (tileInk > Math.Max(4, area * 0.05))
                {
                    return false;
                }

                ink += tileInk;
                total += area;
            }
        }

        return total > 0 && faint <= total * 0.015 && ink <= total * 0.003 && strong <= total * 0.001;
    }

    private static (int R, int G, int B) PixelAt(RenderedPage image, int x, int y)
    {
        var i = y * image.Stride + x * 4; // BGRA
        return (image.Pixels[i + 2], image.Pixels[i + 1], image.Pixels[i]);
    }

    private static int Difference((int R, int G, int B) a, (int R, int G, int B) b) =>
        Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    private static (int R, int G, int B) Median(RenderedPage image, int left, int top, int right, int bottom)
    {
        Span<int> red = stackalloc int[256], green = stackalloc int[256], blue = stackalloc int[256];
        red.Clear();
        green.Clear();
        blue.Clear();
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                var pixel = PixelAt(image, x, y);
                red[pixel.R]++;
                green[pixel.G]++;
                blue[pixel.B]++;
            }
        }

        var half = Math.Max(0, (right - left) * (bottom - top)) / 2;
        return (Middle(red, half), Middle(green, half), Middle(blue, half));

        static int Middle(Span<int> histogram, int half)
        {
            var cumulative = 0;
            for (var level = 0; level < 256; level++)
            {
                cumulative += histogram[level];
                if (cumulative > half)
                {
                    return level;
                }
            }

            return 255;
        }
    }
}
