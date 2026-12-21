using System.Security.Cryptography;
using System.Text;
using GodotPCKExplorer;
using NUnit.Framework;

namespace Tests;

[TestFixture]
public sealed class PCKRegressionTests
{
    sealed class ShortReadStream : MemoryStream
    {
        readonly int _maxChunk;
        public ShortReadStream(byte[] data, int maxChunk) : base(data, writable: false) => _maxChunk = maxChunk;
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, _maxChunk));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, _maxChunk)]);
    }

    [Test]
    public void GetStreamMD5_HandlesShortReads()
    {
        byte[] expected = Enumerable.Range(0, 150_123).Select(i => (byte)(i * 31)).ToArray();
        using var stream = new ShortReadStream(expected, 7);
        byte[] actual = PCKUtils.GetStreamMD5(stream);
        Assert.That(actual, Is.EqualTo(MD5.HashData(expected)));
    }

    [Test]
    public void ReadStreamAsMemoryBlocks_HandlesShortReadsAndPreservesBytes()
    {
        byte[] expected = Enumerable.Range(0, PCKUtils.BUFFER_MAX_SIZE + 91).Select(i => (byte)(i * 13)).ToArray();
        using var stream = new ShortReadStream(expected, 11);
        using var output = new MemoryStream();
        foreach (ReadOnlyMemory<byte> block in PCKUtils.ReadStreamAsMemoryBlocks(stream))
            output.Write(block.Span);
        Assert.That(output.ToArray(), Is.EqualTo(expected));
    }

    [TestCase(0, 2, 4, 0, true)]
    [TestCase(1, 3, 5, 0, true)]
    [TestCase(2, 4, 4, 0, true)]
    [TestCase(3, 4, 5, 0, true)]
    [TestCase(2, 5, 0, 0, false)]
    [TestCase(3, 4, 4, 99, false)]
    [TestCase(-1, 4, 5, 0, false)]
    public void IsVersionInAllowedLimits_RejectsUnsupportedVersionRanges(int pack, int major, int minor, int revision, bool expected)
    {
        Assert.That(PCKUtils.IsVersionInAllowedLimits(new PCKVersion(pack, major, minor, revision)), Is.EqualTo(expected));
    }

    [TestCase(0, 2, 0, 0, true)]
    [TestCase(1, 3, 5, 3, true)]
    [TestCase(2, 5, 0, 0, true)]
    [TestCase(3, 4, 0, 2, true)]
    [TestCase(3, 4, 5, 0, true)]
    [TestCase(4, 4, 5, 0, false)]
    [TestCase(-1, 4, 5, 0, false)]
    [TestCase(3, -1, 5, 0, false)]
    public void IsPCKVersionStructurallySupported_DoesNotCoupleLayoutToEngineVersion(int pack, int major, int minor, int revision, bool expected)
    {
        Assert.That(PCKUtils.IsPCKVersionStructurallySupported(new PCKVersion(pack, major, minor, revision)), Is.EqualTo(expected));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    public void GetPaddingToAlignment_ReturnsComplementToEight(long remainder)
    {
        Assert.That(PCKUtils.GetPaddingToAlignment(remainder, 8), Is.EqualTo((8 - remainder) % 8));
    }

    [Test]
    public void AddPadding_WritesTheRequestedNumberOfBytes()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            PCKUtils.AddPadding(writer, PCKUtils.BUFFER_MAX_SIZE + 3);
        Assert.That(stream.Length, Is.EqualTo(PCKUtils.BUFFER_MAX_SIZE + 3));
    }

    [Test]
    public void GetSafeExtractionPath_AllowsNormalRelativePath()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string target = PCKUtils.GetSafeExtractionPath(root, "folder/subfolder/file.pck");
        Assert.That(Path.GetFullPath(target), Is.EqualTo(Path.GetFullPath(Path.Combine(root, "folder", "subfolder", "file.pck"))));
    }

    [TestCase("../outside.txt")]
    [TestCase("..\\outside.txt")]
    [TestCase("C:\\Windows\\system.ini")]
    [TestCase("C:relative\\outside.txt")]
    [TestCase("\\server\\share\\file.txt")]
    [TestCase("folder/../outside.txt")]
    [TestCase("folder\0bad.txt")]
    public void GetSafeExtractionPath_RejectsUnsafePath(string path)
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.Throws<InvalidDataException>(() => PCKUtils.GetSafeExtractionPath(root, path));
    }
    [TestCase("res://folder/file.txt")]
    [TestCase("user://save/game.dat")]
    public void ValidatePCKVirtualPath_AllowsValidGodotPaths(string path)
    {
        Assert.DoesNotThrow(() => PCKUtils.ValidatePCKVirtualPath(path));
    }

    [TestCase("res://../outside.txt")]
    [TestCase("res://folder/../../outside.txt")]
    [TestCase("user://C:/outside.txt")]
    [TestCase("res://CON.txt")]
    [TestCase("res://CONIN$/pipe")]
    [TestCase("res://CONOUT$/pipe")]
    [TestCase("res://COM¹.txt")]
    [TestCase("res://LPT².txt")]
    [TestCase("res://folder/name.")]
    [TestCase("res://folder/name ")]
    [TestCase("/absolute/path")]
    [TestCase("C:relative/path")]
    public void ValidatePCKVirtualPath_RejectsUnsafeGodotPaths(string path)
    {
        Assert.Throws<InvalidDataException>(() => PCKUtils.ValidatePCKVirtualPath(path));
    }

    [Test]
    public void ValidateSafeExtractionTarget_RejectsTargetsOutsideRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "file.txt");
        Assert.Throws<InvalidDataException>(() => PCKUtils.ValidateSafeExtractionTarget(root, outside));
    }

    [Test]
    public void PCKReader_CloseDoesNotDisposeCallerOwnedReader()
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(PCKUtils.PCK_MAGIC);
            writer.Write(1); // Godot 3 PCK format
            writer.Write(3);
            writer.Write(5);
            writer.Write(0);
            writer.Write(new byte[16 * sizeof(int)]);
            writer.Write(0); // file count
        }
        stream.Position = 0;

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        using var pckReader = new PCKReader();
        Assert.That(pckReader.OpenFile(reader, show_NotPCKError: false), Is.True);
        pckReader.Close();

        Assert.That(reader.BaseStream.CanRead, Is.True);
        reader.BaseStream.Position = 0;
        Assert.That(reader.ReadInt32(), Is.EqualTo(PCKUtils.PCK_MAGIC));

        // The Bruteforcer reuses one input stream for successive candidate keys.
        reader.BaseStream.Position = 0;
        Assert.That(pckReader.OpenFile(reader, show_NotPCKError: false), Is.True);
        pckReader.Close();
        Assert.That(reader.BaseStream.CanRead, Is.True);
    }

    [Test]
    public void PCKReader_FailedOpenDoesNotDisposeCallerOwnedReader()
    {
        using var stream = new MemoryStream(new byte[] { 1, 2, 3, 4 });
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        using var pckReader = new PCKReader();

        Assert.That(pckReader.OpenFile(reader, show_NotPCKError: false), Is.False);
        Assert.That(reader.BaseStream.CanRead, Is.True);
        reader.BaseStream.Position = 0;
        Assert.That(reader.ReadByte(), Is.EqualTo(1));
    }

}

