using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;

namespace ClipScribe.Windows;

internal sealed record TextSelection(Target Target, string Text);
internal sealed record DeliveryResult(bool Pasted, bool ClipboardRestored);

internal static class TextDelivery
{
    private const ushort PasteKey = 0x56;

    public static async Task<DeliveryResult> DeliverAsync(
        string text, Target target, bool paste, bool keep, bool includeInHistory, CancellationToken ct = default)
    {
        var attemptPaste = paste && await WaitForPasteTargetAsync(target, ct);
        ct.ThrowIfCancellationRequested();
        DataObject? previous = null;
        await RetryClipboardAsync(() =>
        {
            attemptPaste = attemptPaste && target.IsCurrent && !DesktopInput.ChordKeysAreDown(PasteKey);
            if (keep && attemptPaste) previous = Snapshot();
            Copy(text, !attemptPaste || includeInHistory);
        }, ct);
        var sequence = GetClipboardSequenceNumber();
        if (!attemptPaste || !target.IsCurrent || !DesktopInput.Chord(PasteKey))
            return new DeliveryResult(false, false);
        if (previous is null) return new DeliveryResult(true, false);

        await Task.Delay(850, CancellationToken.None);
        return new DeliveryResult(true, RestoreIfCurrent(previous, sequence));
    }

    private static async Task<bool> WaitForPasteTargetAsync(Target target, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        do
        {
            ct.ThrowIfCancellationRequested();
            if (!target.IsCurrent) return false;
            if (!DesktopInput.ChordKeysAreDown(PasteKey))
            {
                if (target.Field is null) return true;

                var focus = await ReadFocusAsync(target.ProcessId, ct, readSelection: false);
                if (!target.IsCurrent) return false;
                if (focus is not null && focus.Id != target.Field) return false;
                if (focus is not null && !DesktopInput.ChordKeysAreDown(PasteKey)) return true;
            }

            await Task.Delay(25, ct);
        } while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2));

        return false;
    }

    public static async Task<TextSelection> CaptureAsync(Target target, Shortcut shortcut, CancellationToken ct)
    {
        for (var trial = 0; trial < 50 && shortcut.AnyKeyIsDown; trial++) await Task.Delay(20, ct);
        ct.ThrowIfCancellationRequested();
        EnsureTarget(target);
        var focused = await ReadFocusAsync(target.ProcessId, ct);
        EnsureTarget(target);
        target = target with { Field = focused?.Id };
        if (!string.IsNullOrWhiteSpace(focused?.Selection)) return new TextSelection(target, focused.Selection);

        var previous = Snapshot() ?? throw new InvalidOperationException(
            "ClipScribe could not preserve the current clipboard. Copy the selected text and try again.");
        var before = GetClipboardSequenceNumber();
        if (!DesktopInput.Chord(0x43)) throw new InvalidOperationException("Windows could not copy the selection.");
        uint after = before;
        try
        {
            for (var trial = 0; trial < 20 && after == before; trial++)
            {
                await Task.Delay(25, CancellationToken.None);
                after = GetClipboardSequenceNumber();
            }
            ct.ThrowIfCancellationRequested();
            EnsureTarget(target);
            if (after != before && Clipboard.ContainsText() && Clipboard.GetText() is { } result &&
                !string.IsNullOrWhiteSpace(result))
                return new TextSelection(target, result);

            throw new InvalidOperationException("Select some text in the active application first.");
        }
        finally
        {
            if (after != before) RestoreIfCurrent(previous, after);
        }
    }

    public static async Task<DeliveryResult> ReplaceAsync(string text, TextSelection selection, bool keep, bool includeInHistory,
        CancellationToken ct)
    {
        var target = selection.Target;
        string? current = null;
        if (await SameFieldAsync(target, ct))
        {
            try { current = (await CaptureAsync(target, default, ct)).Text; }
            catch (InvalidOperationException) { }
        }
        return await DeliverAsync(text, target, current == selection.Text, keep, includeInHistory, ct);
    }

    private sealed record FocusDetails(string Id, string? Selection);

    public static async Task<Target> SnapshotTargetAsync(Target target, CancellationToken ct)
    {
        if (!target.IsCurrent) return target;
        var focused = await ReadFocusAsync(target.ProcessId, ct, readSelection: false);
        return target with { Field = focused?.Id };
    }

    private static async Task<bool> SameFieldAsync(Target target, CancellationToken ct)
    {
        if (!target.IsCurrent) return false;
        if (target.Field is null) return true;
        var focus = await ReadFocusAsync(target.ProcessId, ct, readSelection: false);
        return target.IsCurrent && focus?.Id == target.Field;
    }

    private static async Task<FocusDetails?> ReadFocusAsync(uint process, CancellationToken ct, bool readSelection = true)
    {
        try
        {
            return await Task.Run(() =>
            {
                var element = AutomationElement.FocusedElement;
                if (element is null || element.Current.ProcessId != process) return null;
                var id = string.Join(".", element.GetRuntimeId());
                var selection = readSelection && element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)
                    ? string.Join("\n", ((TextPattern)pattern).GetSelection().Select(range => range.GetText(-1))) : null;
                return new FocusDetails(id, selection);
            }, ct).WaitAsync(TimeSpan.FromMilliseconds(400), ct);
        }
        catch (Exception error) when (error is COMException or ElementNotAvailableException or InvalidOperationException or
            TimeoutException or UnauthorizedAccessException)
        { return null; }
    }

    private static void EnsureTarget(Target target)
    {
        if (!target.IsCurrent) throw new InvalidOperationException("The original text field no longer has focus.");
    }

    private static void Copy(string text, bool includeInHistory)
    {
        var data = new DataObject(DataFormats.UnicodeText, text);
        if (!includeInHistory)
        {
            data.SetData("CanIncludeInClipboardHistory", new MemoryStream(new byte[4]));
            data.SetData("CanUploadToCloudClipboard", new MemoryStream(new byte[4]));
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream());
        }
        Clipboard.SetDataObject(data, true);
    }

    public static Task CopyAsync(string text) => RetryClipboardAsync(() => Copy(text, true), CancellationToken.None);

    private static DataObject? Snapshot()
    {
        try
        {
            var old = Clipboard.GetDataObject();
            var snapshot = new DataObject();
            if (old is null) return snapshot;
            var formats = old.GetFormats(false);
            foreach (var format in formats)
            {
                if (format == "System.String" && formats.Contains(DataFormats.UnicodeText)) continue;
                if (format is not ("UnicodeText" or "Text" or "OEMText" or "HTML Format" or "Rich Text Format" or
                    "FileDrop" or "Bitmap" or "DeviceIndependentBitmap" or "PNG" or "Locale" or
                    "CanIncludeInClipboardHistory" or "CanUploadToCloudClipboard"))
                    return null;
                var value = old.GetData(format, autoConvert: false);
                switch (value)
                {
                    case Stream stream:
                        using (stream)
                        {
                            if (stream.Length > 32_000_000) return null;
                            var copy = new MemoryStream();
                            stream.CopyTo(copy);
                            copy.Position = 0;
                            snapshot.SetData(format, copy, false);
                        }
                        break;
                    case string or byte[] or string[]:
                        snapshot.SetData(format, value, false);
                        break;
                    case System.Windows.Media.Imaging.BitmapSource bitmap:
                        snapshot.SetData(format, bitmap.Clone(), false);
                        break;
                    default:
                        return null;
                }
            }
            return snapshot;
        }
        catch (Exception error) when (error is COMException or ExternalException or IOException or NotSupportedException)
        { return null; }
    }

    private static bool RestoreIfCurrent(DataObject previous, uint sequence)
    {
        if (GetClipboardSequenceNumber() != sequence) return false;
        try
        {
            if (previous.GetFormats(false).Length == 0) Clipboard.Clear();
            else Clipboard.SetDataObject(previous, true);
            return true;
        }
        catch (ExternalException) { return false; }
    }

    private static async Task RetryClipboardAsync(Action operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { operation(); return; }
            catch (ExternalException) when (attempt < 7) { await Task.Delay(30, ct); }
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
