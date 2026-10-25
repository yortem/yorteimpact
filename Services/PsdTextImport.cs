using System;
using System.Windows.Media;
using YorteImpact.Models;

namespace YorteImpact.Services;

/// <summary>Turns the text read from a PSD layer into an editable text element.</summary>
public static class PsdTextImport
{
    public static TextElement Create(PsdTextLayer info,
        double x, double y, double width, double height, double opacityPercent)
    {
        string family = PsdFontResolver.Resolve(info.FontName);
        bool familyBold = PsdFontResolver.LooksBold(family);
        bool familyItalic = PsdFontResolver.LooksItalic(family);
        bool sourceBold = info.Bold || PsdFontResolver.LooksBold(info.FontName);
        bool sourceItalic = info.Italic || PsdFontResolver.LooksItalic(info.FontName);

        var element = new TextElement
        {
            Text = info.Text,
            FontFamilyName = family,
            FontSize = info.FontSize,
            TextColor1 = Color.FromRgb(info.Red, info.Green, info.Blue),
            IsBold = sourceBold && !familyBold,
            IsItalic = sourceItalic && !familyItalic,
            LetterSpacing = info.LetterSpacing,
            LineSpacing = info.LineSpacing,
            Opacity = Math.Clamp(opacityPercent, 0, 100),
            RotationAngle = info.Rotation,
            Direction = info.Rtl switch
            {
                true => TextDirection.Rtl,
                false => TextDirection.Ltr,
                _ => TextDirection.Auto,
            },
            IsUnderline = info.Underline,
            IsStrikethrough = info.Strikethrough,
        };

        // Only wrap when the unwrapped text is clearly wider than its box; point
        // text that already breaks on hard returns keeps its natural lines even
        // when the fallback font is a little wider.
        if (info.WrapWidth > 0 && element.Width > info.WrapWidth * 1.2)
            element.WrapWidth = info.WrapWidth;

        element.Alignment = Alignment(info.Justification, element.IsRtl);

        // Rotated text is placed by its center so the rotation keeps it in place;
        // upright text keeps the side it was aligned to in Photoshop.
        double centerX = x + width / 2;
        double centerY = y + height / 2;
        if (Math.Abs(info.Rotation) > 0.5)
        {
            element.X = centerX - element.Width / 2;
        }
        else
        {
            element.X = info.Justification switch
            {
                1 => x + width - element.Width,
                2 => centerX - element.Width / 2,
                _ => x,
            };
        }
        element.Y = centerY - element.Height / 2;
        element.EnableAnchoring();
        return element;
    }

    private static TextAlign Alignment(int justification, bool isRtl)
    {
        var alignment = justification switch
        {
            1 => TextAlign.Right,
            2 => TextAlign.Center,
            _ => TextAlign.Left,
        };

        if (!isRtl) return alignment;
        return alignment switch
        {
            TextAlign.Left => TextAlign.Right,
            TextAlign.Right => TextAlign.Left,
            _ => TextAlign.Center,
        };
    }
}
