using System.Net;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using PrintavoShipper.Core.Models;

namespace PrintavoShipper.App.Services;

/// <summary>The tracking bullet each shipment puts at the top of its order's Printavo customer note: building it, adding it, and taking it back out when the shipment is voided.</summary>
public static partial class TrackingNote
{
    private const string ListOpen = "<ul>";

    public enum RemovalResult
    {
        Removed,

        /// <summary>The tracking number is nowhere in the note — someone already removed it.</summary>
        NotInNote,

        /// <summary>The tracking number is there, but not as the bullet this app wrote, so it's left for a person to sort out.</summary>
        ChangedByHand
    }

    /// <summary>
    /// One bullet (an li, wrapped into a list by Prepend) per shipment,
    /// matching this shop's existing customerNote
    /// shorthand convention (short, all-caps flags like "SPLIT SHIPS - SEE
    /// BELOW"). An order with only one possible ship-to address just gets
    /// the method and tracking number; an order with multiple ship-to
    /// addresses available (customAddresses on the order) is prefixed with
    /// which address this particular shipment went to, since staff need to
    /// tell the accumulated lines apart. Only the first package's tracking
    /// number is shown (multi-box shipments all travel together, so
    /// customers only need one number to track the shipment) and it's
    /// bolded for visibility. An optional staff note (e.g. "DESIGN 1 &amp;
    /// DESIGN 2") is appended in parentheses after the tracking number —
    /// HTML-encoded since it's free text landing straight in an HTML field.
    /// </summary>
    public static string BuildItem(ShipmentRecord record)
    {
        var trackingText = record.FirstTrackingNumber ?? "n/a";
        var service = record.ServiceLevelName.ToUpperInvariant();
        var notesSuffix = string.IsNullOrWhiteSpace(record.Notes)
            ? string.Empty
            : $" ({WebUtility.HtmlEncode(record.Notes.Trim())})";

        var line = record.HasMultipleShipToAddresses && !string.IsNullOrWhiteSpace(record.ShipToLabel)
            ? $"{record.ShipToLabel.ToUpperInvariant()} - {service}: <strong>{trackingText}</strong>{notesSuffix}"
            : $"{service}: <strong>{trackingText}</strong>{notesSuffix}";

        return $"<li>{line}</li>";
    }

    /// <summary>
    /// Puts the shipment's bullet first, so the most recent shipment is always
    /// the first thing the customer sees. A note already opening with a
    /// bulleted list (typically an earlier shipment's tracking bullet) gets it
    /// inserted as that list's first item, so repeat shipments stack into one
    /// list instead of a run of separate single-item lists.
    /// </summary>
    public static string Prepend(string note, ShipmentRecord record)
    {
        var item = BuildItem(record);
        return note.StartsWith(ListOpen, StringComparison.OrdinalIgnoreCase)
            ? ListOpen + item + note[ListOpen.Length..]
            : $"{ListOpen}{item}</ul>{note}";
    }

    /// <summary>
    /// Cuts the shipment's bullet out of the note (and its list, if that
    /// leaves it empty). Compared by text rather than exact HTML, since
    /// Printavo's editor may have rewritten the markup — but the cut itself is
    /// made in the original string, so nothing else in the note is touched.
    /// </summary>
    public static RemovalResult TryRemove(string note, ShipmentRecord record, out string newNote)
    {
        newNote = note;
        if (string.IsNullOrWhiteSpace(record.FirstTrackingNumber)
            || !note.Contains(record.FirstTrackingNumber, StringComparison.OrdinalIgnoreCase))
        {
            return RemovalResult.NotInNote;
        }

        var expected = TextOf(BuildItem(record));
        var document = new HtmlDocument();
        document.LoadHtml(note);
        var item = document.DocumentNode.Descendants("li").FirstOrDefault(li => TextOf(li.OuterHtml) == expected);
        if (item is null)
        {
            return RemovalResult.ChangedByHand;
        }

        var start = item.OuterStartIndex;
        var end = start + item.OuterLength;
        if (start < 0 || end > note.Length
            || !note[start..end].StartsWith("<li", StringComparison.OrdinalIgnoreCase)
            || !note[start..end].EndsWith("</li>", StringComparison.OrdinalIgnoreCase))
        {
            return RemovalResult.ChangedByHand;
        }

        var before = note[..start];
        var after = note[end..];
        if (EmptyListStart().Match(before) is { Success: true } open && EmptyListEnd().Match(after) is { Success: true } close)
        {
            before = before[..open.Index];
            after = after[close.Length..];
        }

        newNote = before + after;
        return RemovalResult.Removed;
    }

    private static string TextOf(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        // \s covers the &nbsp; editors like to insert.
        return Whitespace().Replace(HtmlEntity.DeEntitize(document.DocumentNode.InnerText), " ").Trim();
    }

    [GeneratedRegex(@"<ul[^>]*>\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex EmptyListStart();

    [GeneratedRegex(@"^\s*</ul>", RegexOptions.IgnoreCase)]
    private static partial Regex EmptyListEnd();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
