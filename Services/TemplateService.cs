using System.Windows;
using System.Windows.Media;
using YorteImpact.Models;

namespace YorteImpact.Services;

/// <summary>
/// Ready-made split, collage and masonry layouts for the Elements sidebar.
/// Templates are normalized cells; <see cref="BuildSlots"/> applies the side
/// margin and the gap between cells to a target rectangle.
/// </summary>
public static class TemplateService
{
    public static IReadOnlyList<LayoutTemplate> All { get; } = BuildCatalog();
    public static IReadOnlyList<LayoutTemplate> Splits { get; } =
        All.Where(c => c.Group == "Splits").ToList();
    public static IReadOnlyList<LayoutTemplate> Collages { get; } =
        All.Where(c => c.Group == "Collages").ToList();
    public static IReadOnlyList<LayoutTemplate> Masonry { get; } =
        All.Where(c => c.Group == "Masonry").ToList();

    public static IReadOnlyList<Rect> BuildSlots(LayoutTemplate template, Rect area,
        double margin, double gap)
    {
        if (template.Cells.Count == 0 || area.Width <= 0 || area.Height <= 0)
            return Array.Empty<Rect>();

        double maxInset = Math.Max(0, Math.Min(area.Width, area.Height) / 2 - 1);
        margin = Math.Clamp(margin, 0, maxInset);
        gap = Math.Clamp(gap, 0, maxInset * 2);
        double halfGap = gap / 2;

        // Expand by half the gap first so the outer cells still start exactly
        // at the requested side margin after every cell is inset by half a gap.
        var content = new Rect(
            area.X + margin - halfGap,
            area.Y + margin - halfGap,
            Math.Max(1, area.Width - margin * 2 + gap),
            Math.Max(1, area.Height - margin * 2 + gap));

        var slots = new List<Rect>(template.Cells.Count);
        foreach (var cell in template.Cells)
        {
            slots.Add(new Rect(
                content.X + cell.X * content.Width + halfGap,
                content.Y + cell.Y * content.Height + halfGap,
                Math.Max(1, cell.Width * content.Width - gap),
                Math.Max(1, cell.Height * content.Height - gap)));
        }
        return slots;
    }

    public static ImageSource CreatePreview(LayoutTemplate template, double margin,
        double gap, double artboardWidth, double artboardHeight)
    {
        const double width = 160;
        const double height = 104;
        const double padding = 8;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var backdrop = new SolidColorBrush(Color.FromRgb(0x04, 0x07, 0x0D));
            backdrop.Freeze();
            dc.DrawRoundedRectangle(backdrop, null, new Rect(0, 0, width, height), 3, 3);

            double scale = Math.Min(
                (width - padding * 2) / Math.Max(1, artboardWidth),
                (height - padding * 2) / Math.Max(1, artboardHeight));
            double artWidth = Math.Max(1, artboardWidth * scale);
            double artHeight = Math.Max(1, artboardHeight * scale);
            var art = new Rect(
                (width - artWidth) / 2,
                (height - artHeight) / 2,
                artWidth,
                artHeight);

            var artFill = new SolidColorBrush(Color.FromRgb(0x07, 0x0B, 0x12));
            var artLine = new Pen(new SolidColorBrush(Color.FromRgb(0x1A, 0x26, 0x36)), 1);
            artFill.Freeze();
            artLine.Freeze();
            dc.DrawRectangle(artFill, artLine, art);

            var slots = BuildSlots(template, art, margin * scale, gap * scale);
            var slotFill = new SolidColorBrush(Color.FromRgb(0x3A, 0x57, 0x78));
            slotFill.Freeze();

            foreach (var slot in slots)
                dc.DrawRoundedRectangle(slotFill, null, slot, 2, 2);
        }

        var image = new DrawingImage(visual.Drawing);
        image.Freeze();
        return image;
    }

    private static IReadOnlyList<LayoutTemplate> BuildCatalog()
    {
        var list = new List<LayoutTemplate>();
        void Add(string id, string name, string group, IReadOnlyList<Rect> cells) =>
            list.Add(new LayoutTemplate { Id = id, Name = name, Group = group, Cells = cells });

        Add("split-left-right", "Left / Right", "Splits", Columns(2));
        Add("split-top-bottom", "Top / Bottom", "Splits", Rows(2));

        Add("collage-3-columns", "3 · 3 columns", "Collages", Columns(3));
        Add("collage-3-big-left", "3 · Big left", "Collages", BigLeft(1, 2));
        Add("collage-3-big-right", "3 · Big right", "Collages", BigRight(1, 2));
        Add("collage-3-big-top", "3 · Big top", "Collages", BigTop(2));
        Add("collage-3-big-bottom", "3 · Big bottom", "Collages", BigBottom(2));
        Add("collage-4-grid", "4 · 2 × 2", "Collages", Grid(2, 2));
        Add("collage-4-big-left", "4 · Big left", "Collages", BigLeft(1, 3));
        Add("collage-5-two-three", "5 · 2 + 3", "Collages",
            Columns(2, h: 0.5).Concat(Columns(3, y: 0.5, h: 0.5)).ToList());
        Add("collage-5-big-left", "5 · Big left", "Collages", BigLeft(2, 2));
        Add("collage-6-grid", "6 · 3 × 2", "Collages", Grid(3, 2));
        Add("collage-7-four-three", "7 · 4 + 3", "Collages",
            Columns(4, h: 0.5).Concat(Columns(3, y: 0.5, h: 0.5)).ToList());
        Add("collage-8-grid", "8 · 4 × 2", "Collages", Grid(4, 2));
        Add("collage-9-grid", "9 · 3 × 3", "Collages", Grid(3, 3));
        Add("collage-10-grid", "10 · 5 × 2", "Collages", Grid(5, 2));

        Add("masonry-5", "5 · Masonry", "Masonry", MasonryCells(
            new[] { 0.58, 0.42 },
            new[] { 0.30, 0.38, 0.32 }));
        Add("masonry-6", "6 · Masonry", "Masonry", MasonryCells(
            new[] { 0.55, 0.45 },
            new[] { 0.40, 0.60 },
            new[] { 0.30, 0.70 }));
        Add("masonry-7", "7 · Masonry", "Masonry", MasonryCells(
            new[] { 0.55, 0.45 },
            new[] { 0.30, 0.35, 0.35 },
            new[] { 0.60, 0.40 }));
        Add("masonry-8", "8 · Masonry", "Masonry", MasonryCells(
            new[] { 0.30, 0.40, 0.30 },
            new[] { 0.55, 0.45 },
            new[] { 0.35, 0.30, 0.35 }));
        Add("masonry-9", "9 · Masonry", "Masonry", MasonryCells(
            new[] { 0.30, 0.40, 0.30 },
            new[] { 0.45, 0.30, 0.25 },
            new[] { 0.35, 0.30, 0.35 }));
        Add("masonry-10", "10 · Masonry", "Masonry", MasonryCells(
            new[] { 0.32, 0.36, 0.32 },
            new[] { 0.22, 0.28, 0.26, 0.24 },
            new[] { 0.38, 0.30, 0.32 }));
        return list;
    }

    private static IReadOnlyList<Rect> Columns(int count,
        double x = 0, double y = 0, double w = 1, double h = 1)
    {
        var cells = new List<Rect>(count);
        double cellWidth = w / count;
        for (int i = 0; i < count; i++)
            cells.Add(new Rect(x + i * cellWidth, y, cellWidth, h));
        return cells;
    }

    private static IReadOnlyList<Rect> Rows(int count,
        double x = 0, double y = 0, double w = 1, double h = 1)
    {
        var cells = new List<Rect>(count);
        double cellHeight = h / count;
        for (int i = 0; i < count; i++)
            cells.Add(new Rect(x, y + i * cellHeight, w, cellHeight));
        return cells;
    }

    private static IReadOnlyList<Rect> Grid(int columns, int rows,
        double x = 0, double y = 0, double w = 1, double h = 1)
    {
        var cells = new List<Rect>(columns * rows);
        double cellWidth = w / columns;
        double cellHeight = h / rows;
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
                cells.Add(new Rect(x + column * cellWidth, y + row * cellHeight,
                    cellWidth, cellHeight));
        return cells;
    }

    private static IReadOnlyList<Rect> BigLeft(int rightColumns, int rightRows)
    {
        var cells = new List<Rect> { new(0, 0, 0.5, 1) };
        cells.AddRange(Grid(rightColumns, rightRows, 0.5, 0, 0.5, 1));
        return cells;
    }

    private static IReadOnlyList<Rect> BigRight(int leftColumns, int leftRows)
    {
        var cells = new List<Rect> { new(0.5, 0, 0.5, 1) };
        cells.AddRange(Grid(leftColumns, leftRows, 0, 0, 0.5, 1));
        return cells;
    }

    private static IReadOnlyList<Rect> BigTop(int bottomColumns)
    {
        var cells = new List<Rect> { new(0, 0, 1, 0.5) };
        cells.AddRange(Columns(bottomColumns, y: 0.5, h: 0.5));
        return cells;
    }

    private static IReadOnlyList<Rect> BigBottom(int topColumns)
    {
        var cells = new List<Rect> { new(0, 0.5, 1, 0.5) };
        cells.AddRange(Columns(topColumns, y: 0, h: 0.5));
        return cells;
    }

    private static IReadOnlyList<Rect> MasonryCells(params double[][] columnHeights)
    {
        var cells = new List<Rect>();
        double columnWidth = 1.0 / columnHeights.Length;
        for (int column = 0; column < columnHeights.Length; column++)
        {
            double y = 0;
            foreach (double height in columnHeights[column])
            {
                cells.Add(new Rect(column * columnWidth, y, columnWidth, height));
                y += height;
            }
        }
        return cells;
    }
}
