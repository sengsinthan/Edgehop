using System.Windows.Media;
using System.Windows.Media.Imaging;
using Edgehop.Config;
using Edgehop.Input;
using Edgehop.Network;
using Edgehop.UI;

namespace Edgehop.Tests;

public sealed class LockKeyTrackerTests
{
    private const uint Caps = 0x14;
    private const uint Num = 0x90;

    [Fact]
    public void Press_Toggles_ReleaseDoesNot()
    {
        var tracker = new LockKeyTracker();
        tracker.Seed(LockKeys.None);

        tracker.OnKey(Caps, down: true);
        Assert.Equal(LockKeys.CapsLock, tracker.State);
        tracker.OnKey(Caps, down: false);
        Assert.Equal(LockKeys.CapsLock, tracker.State);
        tracker.OnKey(Caps, down: true);
        tracker.OnKey(Caps, down: false);
        Assert.Equal(LockKeys.None, tracker.State);
    }

    [Fact]
    public void AutoRepeat_TogglesOnce()
    {
        var tracker = new LockKeyTracker();
        tracker.Seed(LockKeys.None);

        for (var i = 0; i < 10; i++)
            tracker.OnKey(Caps, down: true); // held for a second
        tracker.OnKey(Caps, down: false);

        Assert.Equal(LockKeys.CapsLock, tracker.State);
    }

    [Fact]
    public void KeysAreIndependent_AndOtherKeysChangeNothing()
    {
        var tracker = new LockKeyTracker();
        tracker.Seed(LockKeys.CapsLock);

        tracker.OnKey(Num, down: true);
        tracker.OnKey(0x41, down: true);
        tracker.OnKey(0x41, down: false);
        tracker.OnKey(Num, down: false);

        Assert.Equal(LockKeys.All, tracker.State);
    }

    [Fact]
    public void Seed_ForgetsHeldKeys()
    {
        var tracker = new LockKeyTracker();
        tracker.OnKey(Caps, down: true); // its release happened on a secure screen
        tracker.Seed(LockKeys.None);

        tracker.OnKey(Caps, down: true);

        Assert.Equal(LockKeys.CapsLock, tracker.State);
    }

    [Fact]
    public void Adopt_SetsOnlyTheGivenKeys()
    {
        var tracker = new LockKeyTracker();
        tracker.Seed(LockKeys.CapsLock); // pressed on a client: Caps on there, off here

        tracker.Adopt(actual: LockKeys.NumLock, keys: LockKeys.NumLock);

        Assert.Equal(LockKeys.All, tracker.State);
    }

    [Theory]
    [InlineData(LockKeys.None, LockKeys.None, LockKeys.All, LockKeys.None)]
    [InlineData(LockKeys.None, LockKeys.CapsLock, LockKeys.All, LockKeys.CapsLock)]
    [InlineData(LockKeys.CapsLock, LockKeys.NumLock, LockKeys.All, LockKeys.All)]
    [InlineData(LockKeys.CapsLock, LockKeys.NumLock, LockKeys.CapsLock, LockKeys.CapsLock)] // Num Lock not synced
    [InlineData(LockKeys.All, LockKeys.None, LockKeys.None, LockKeys.None)]                // nothing synced
    public void TapsNeeded_AreTheSyncedKeysThatDiffer(LockKeys current, LockKeys wanted, LockKeys synced, LockKeys taps)
    {
        Assert.Equal(taps, LockKeyTracker.TapsNeeded(current, wanted, synced));
    }

    [Fact]
    public void PressesOnTheClient_AreTappedOnReturn()
    {
        // Server: Caps off. Control goes to a client (synced: off there too), Caps is pressed there.
        var tracker = new LockKeyTracker();
        tracker.Seed(LockKeys.None);
        tracker.OnKey(Caps, down: true);
        tracker.OnKey(Caps, down: false);

        // Back on the server, whose own state never changed (the press was suppressed here).
        Assert.Equal(LockKeys.CapsLock, LockKeyTracker.TapsNeeded(LockKeys.None, tracker.State, LockKeys.All));
    }

    [Fact]
    public void Settings_DefaultOn_AndOldConfigsGetThem()
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("config.json"), $$"""{ "DeviceId": "{{Guid.NewGuid()}}", "DisplayName": "X", "ShareClipboard": true }""");
        var configuration = new ConfigurationManager(dir.Path);

        configuration.Load();

        var config = configuration.Config;
        Assert.True(config.SyncCapsLock);
        Assert.True(config.SyncNumLock);
        Assert.False(config.LockWithServer);
        Assert.True(config.ShareClipboardImages);
    }
}

public sealed class ClipboardTransferTests
{
    private static List<ClipboardMessage> Pieces(ClipboardContent content)
    {
        var outgoing = new OutgoingClipboard(content);
        var pieces = new List<ClipboardMessage>();
        while (outgoing.Next() is { } piece)
            pieces.Add(piece);
        Assert.True(outgoing.IsDone);
        return pieces;
    }

    private static byte[] Bytes(int length) => Enumerable.Range(0, length).Select(i => (byte)(i * 7)).ToArray();

    [Fact]
    public void Outgoing_SplitsIntoPiecesInOrder()
    {
        var data = Bytes(2 * Protocol.MaxClipboardChunk + 5);

        var pieces = Pieces(new ClipboardContent(ClipboardFormat.Png, data));

        Assert.Equal([0, Protocol.MaxClipboardChunk, 2 * Protocol.MaxClipboardChunk], pieces.Select(p => p.Offset));
        Assert.Equal([Protocol.MaxClipboardChunk, Protocol.MaxClipboardChunk, 5], pieces.Select(p => p.Data.Length));
        Assert.All(pieces, p => Assert.Equal(data.Length, p.TotalLength));
        Assert.Single(pieces.Select(p => p.TransferId).Distinct());
    }

    [Fact]
    public void Outgoing_EachItemGetsItsOwnTransferId()
    {
        var content = ClipboardContent.FromText("x");

        Assert.NotEqual(new OutgoingClipboard(content).TransferId, new OutgoingClipboard(content).TransferId);
    }

    [Fact]
    public void Assembler_InOrder_GivesTheWholeItemOnce()
    {
        var data = Bytes(3 * Protocol.MaxClipboardChunk);
        var assembler = new ClipboardAssembler();

        var results = Pieces(new ClipboardContent(ClipboardFormat.Png, data)).Select(assembler.Add).ToList();

        Assert.All(results.SkipLast(1), Assert.Null);
        var whole = results[^1]!;
        Assert.Equal(ClipboardFormat.Png, whole.Format);
        Assert.Equal(data, whole.Data);
        Assert.False(assembler.IsCollecting);
    }

    [Fact]
    public void Assembler_SinglePieceText()
    {
        var whole = new ClipboardAssembler().Add(Pieces(ClipboardContent.FromText("héllo")).Single());

        Assert.Equal("héllo", whole!.GetText());
    }

    [Fact]
    public void Assembler_Gap_DropsTheTransfer()
    {
        var pieces = Pieces(new ClipboardContent(ClipboardFormat.Png, Bytes(3 * Protocol.MaxClipboardChunk)));
        var assembler = new ClipboardAssembler();

        Assert.Null(assembler.Add(pieces[0]));
        Assert.Null(assembler.Add(pieces[2])); // the middle piece is missing
        Assert.False(assembler.IsCollecting);
        Assert.Null(assembler.Add(pieces[1])); // too late: no transfer to continue
    }

    [Fact]
    public void Assembler_PieceOfAnotherTransfer_DropsBoth()
    {
        var first = Pieces(new ClipboardContent(ClipboardFormat.Png, Bytes(2 * Protocol.MaxClipboardChunk)));
        var second = Pieces(new ClipboardContent(ClipboardFormat.Png, Bytes(2 * Protocol.MaxClipboardChunk)));
        var assembler = new ClipboardAssembler();

        Assert.Null(assembler.Add(first[0]));
        Assert.Null(assembler.Add(second[1])); // interleaved: not a continuation
        Assert.Null(assembler.Add(first[1]));
        Assert.False(assembler.IsCollecting);
    }

    [Fact]
    public void Assembler_NewTransferFromTheStart_ReplacesTheUnfinishedOne()
    {
        var image = Pieces(new ClipboardContent(ClipboardFormat.Png, Bytes(2 * Protocol.MaxClipboardChunk)));
        var assembler = new ClipboardAssembler();

        Assert.Null(assembler.Add(image[0]));
        var text = assembler.Add(Pieces(ClipboardContent.FromText("newer")).Single());

        Assert.Equal("newer", text!.GetText());
        Assert.Null(assembler.Add(image[1])); // the old one is gone
    }

    [Fact]
    public void Assembler_SameIdDifferentSizeOrFormat_IsDropped()
    {
        var assembler = new ClipboardAssembler();
        assembler.Add(new ClipboardMessage(ClipboardFormat.Png, 9, 10, 0, new byte[4]));

        Assert.Null(assembler.Add(new ClipboardMessage(ClipboardFormat.Png, 9, 11, 4, new byte[4])));
        Assert.False(assembler.IsCollecting);

        assembler.Add(new ClipboardMessage(ClipboardFormat.Png, 9, 10, 0, new byte[4]));
        Assert.Null(assembler.Add(new ClipboardMessage(ClipboardFormat.Text, 9, 10, 4, new byte[6])));
        Assert.False(assembler.IsCollecting);
    }

    [Fact]
    public void Content_InvalidUtf8_HasNoText()
    {
        Assert.Null(new ClipboardContent(ClipboardFormat.Text, [0x41, 0xC3]).GetText());
        Assert.Null(new ClipboardContent(ClipboardFormat.Png, [0x41]).GetText());
    }
}

public sealed class ClipboardImageTests
{
    private static byte[] SmallPng(byte shade = 0x40)
    {
        var pixels = Enumerable.Repeat(shade, 4 * 4 * 4).ToArray();
        var bitmap = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, pixels, 4 * 4);
        return PngData.Encode(bitmap);
    }

    [Fact]
    public void Png_RoundTrips_AndEndsAtIend()
    {
        var png = SmallPng();

        Assert.Same(png, PngData.Trim(png)); // nothing after IEND
        var frame = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        Assert.Equal((4, 4), (frame.PixelWidth, frame.PixelHeight));
    }

    [Fact]
    public void Trim_DropsWhatClipboardMemoryAddsAfterTheImage()
    {
        var png = SmallPng();

        Assert.Equal(png, PngData.Trim([.. png, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' })]
    [InlineData(new byte[] { 0x42, 0x4D, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 })] // a BMP
    public void Trim_RefusesWhatIsntAPng(byte[] data)
    {
        Assert.Null(PngData.Trim(data));
    }

    [Fact]
    public void Trim_RefusesATruncatedPng()
    {
        var png = SmallPng();

        Assert.Null(PngData.Trim(png[..^5]));
    }

    [Fact]
    public void Filter_ReceivedImage_IsNotSentBack()
    {
        var filter = new ClipboardFilter();
        var image = new ClipboardContent(ClipboardFormat.Png, SmallPng());

        Assert.True(filter.OnReceived(image));
        // Writing it raises a local change; reading it back gives the same PNG.
        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange(new ClipboardContent(ClipboardFormat.Png, [.. image.Data])));
    }

    [Fact]
    public void Filter_SameImageTwice_IsSentOnce_ADifferentOneAgain()
    {
        var filter = new ClipboardFilter();

        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange(new ClipboardContent(ClipboardFormat.Png, SmallPng(1))));
        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange(new ClipboardContent(ClipboardFormat.Png, SmallPng(1))));
        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange(new ClipboardContent(ClipboardFormat.Png, SmallPng(2))));
    }

    [Fact]
    public void Filter_TextAndImage_AreNeverConfused()
    {
        var filter = new ClipboardFilter();

        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange(new ClipboardContent(ClipboardFormat.Png, "abc"u8.ToArray())));
        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange("abc"));
    }

    [Fact]
    public void Filter_ImageOver8MB_IsTooLarge_AndWarnedOnce()
    {
        var filter = new ClipboardFilter();
        var big = new ClipboardContent(ClipboardFormat.Png, new byte[Protocol.MaxClipboardImageBytes + 1]);

        Assert.Equal(ClipboardDecision.TooLarge, filter.OnLocalChange(big));
        Assert.Equal(ClipboardDecision.Ignore, filter.OnLocalChange(big));
        Assert.Equal(ClipboardDecision.Send, filter.OnLocalChange(new ClipboardContent(ClipboardFormat.Png, new byte[Protocol.MaxClipboardImageBytes])));
    }
}
