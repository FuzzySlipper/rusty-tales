using System.Globalization;
using System.Text;
using System.Xml;

namespace RustyTales.Kernel.Modules;

/// <summary>
/// Reads an SVG document to check it is well-formed XML rooted at <c>&lt;svg&gt;</c>
/// with positive dimensions (from <c>viewBox</c> or numeric <c>width</c>/<c>height</c>),
/// for DOM-rendered UI skin assets served through the Engine's <c>UiImageRequest</c>.
/// </summary>
public static class SvgImage
{
    /// <summary>Returns <see langword="true"/> when <paramref name="file"/> ends with <c>.svg</c>.</summary>
    public static bool IsSvgPath(string? file) =>
        !string.IsNullOrWhiteSpace(file) && file.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns null and the viewBox/intrinsic size for a valid SVG, or what is wrong with it.</summary>
    public static string? Read(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0;
        height = 0;

        if (bytes.IsEmpty)
        {
            return "is empty.";
        }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return "is not valid UTF-8 text.";
        }

        XmlReaderSettings settings = new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        try
        {
            using StringReader stringReader = new(text);
            using XmlReader reader = XmlReader.Create(stringReader, settings);

            bool foundRoot = false;
            string? viewBoxAttr = null;
            string? widthAttr = null;
            string? heightAttr = null;

            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && !foundRoot)
                {
                    if (!string.Equals(reader.LocalName, "svg", StringComparison.Ordinal))
                    {
                        return $"has root element <{reader.LocalName}> instead of <svg>.";
                    }

                    foundRoot = true;
                    viewBoxAttr = reader.GetAttribute("viewBox");
                    widthAttr = reader.GetAttribute("width");
                    heightAttr = reader.GetAttribute("height");
                }
            }

            if (!foundRoot)
            {
                return "contains no <svg> root element.";
            }

            if (!TryParseViewBox(viewBoxAttr, out double w, out double h)
                && (!TryParseLength(widthAttr, out w) || !TryParseLength(heightAttr, out h)))
            {
                return "must declare positive dimensions via viewBox=\"0 0 W H\" or numeric width and height attributes.";
            }

            if (w <= 0 || h <= 0 || w > 65536 || h > 65536)
            {
                return $"has an impossible SVG size ({w} x {h}).";
            }

            width = Math.Max(1, (int)Math.Ceiling(w));
            height = Math.Max(1, (int)Math.Ceiling(h));
            return null;
        }
        catch (XmlException exception)
        {
            return $"is not well-formed SVG XML: {exception.Message}";
        }
    }

    private static bool TryParseViewBox(string? raw, out double width, out double height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string[] parts = raw.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 4)
        {
            return false;
        }

        return double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out width)
            && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out height)
            && double.IsFinite(width) && double.IsFinite(height)
            && width > 0 && height > 0;
    }

    private static bool TryParseLength(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^2].Trim();
        }
        else if (trimmed.EndsWith('%'))
        {
            return false;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value)
            && value > 0;
    }
}
