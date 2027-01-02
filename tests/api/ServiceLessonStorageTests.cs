using MiGO.Api.Modules.Booking;
using Xunit;

namespace MiGO.Api.Tests;

public sealed class ServiceLessonStorageTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("migo-checkpoint-");
    private readonly DirectoryInfo working, register;
    private string Marker => Path.Combine(register.FullName, "accepted.bin");
    private string Even => Path.Combine(working.FullName, "lessons.bin");
    private string Odd => Path.Combine(working.FullName, "lessons.alt.bin");

    public ServiceLessonStorageTests()
    {
        working = root.CreateSubdirectory("working");
        register = root.CreateSubdirectory("register");
    }

    private ServiceLessonStorage Enroll()
    {
        var store = new ServiceLessonStorage(working, register, false);
        store.Stage(0, [10]);
        store.Accept();
        return store;
    }

    [Fact]
    public void RollbackOfBothWorkingSlotsCannotEraseTheAcceptedSecondAttempt()
    {
        using (var store = Enroll())
        {
            store.Stage(1, [11]);
            store.Accept();
            store.Stage(2, [12]);
            store.Accept();
        }
        var mark = File.ReadAllBytes(Marker);
        File.WriteAllBytes(Even, [10]);
        using (var stale = new ServiceLessonStorage(working, register, true))
        {
            Assert.Throws<InvalidDataException>(() => stale.Open());
            Assert.Throws<InvalidOperationException>(() => stale.Stage(0, [13]));
        }
        Assert.Equal(mark, File.ReadAllBytes(Marker));
        Assert.Equal(new byte[] { 10 }, File.ReadAllBytes(Even));
        Assert.Equal(new byte[] { 11 }, File.ReadAllBytes(Odd));
        File.WriteAllBytes(Even, [12]);
        using var valid = new ServiceLessonStorage(working, register, true);
        var (number, bytes) = valid.Open();
        Assert.Equal(2, number);
        Assert.Equal(new byte[] { 12 }, bytes);
    }

    [Fact]
    public void DamagedStagedSlotCannotAdvanceTheRegisterOrHidePreviousSelection()
    {
        using (var store = Enroll())
        {
            var mark = File.ReadAllBytes(Marker);
            store.Stage(1, [21]);
            File.WriteAllBytes(Odd, [22]);
            Assert.Throws<IOException>(() => store.Accept());
            Assert.Throws<IOException>(() => store.Stage(1, [23]));
            Assert.Equal(mark, File.ReadAllBytes(Marker));
        }
        using var resumed = new ServiceLessonStorage(working, register, true);
        Assert.Equal(0, resumed.Open().Revision);
        resumed.Stage(1, [24]);
        resumed.Accept();
        Assert.Equal(new byte[] { 24 }, File.ReadAllBytes(Odd));
    }

    [Fact]
    public void IndependentRegisterMustRemainAvailableAndUnchangedDuringPublication()
    {
        using (var store = Enroll())
        {
            store.Stage(1, [31]);
            var mark = File.ReadAllBytes(Marker);
            mark[^1] ^= 1;
            File.WriteAllBytes(Marker, mark);
            Assert.Throws<IOException>(() => store.Accept());
            Assert.Equal(mark, File.ReadAllBytes(Marker));
        }
        using (var changed = new ServiceLessonStorage(working, register, true))
            Assert.Throws<InvalidDataException>(() => changed.Open());
        File.Delete(Marker);
        using var lost = new ServiceLessonStorage(working, register, true);
        Assert.Throws<FileNotFoundException>(() => lost.Open());
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void OverlappingDirectoriesAndCompetingRegisterWritersAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new ServiceLessonStorage(working, working, false));
        Assert.Throws<ArgumentException>(() => new ServiceLessonStorage(root, working, false));
        Assert.Throws<ArgumentException>(() => new ServiceLessonStorage(register, root, false));
        var other = root.CreateSubdirectory("other");
        using (var first = Enroll())
        {
            File.WriteAllBytes(Path.Combine(other.FullName, "lessons.bin.lock"), []);
            Assert.Throws<IOException>(() => new ServiceLessonStorage(other, register, true));
            Assert.Throws<InvalidDataException>(() => first.Stage(2, [21]));
            Assert.Throws<InvalidOperationException>(() => first.Accept());
        }
        using var recovered = new ServiceLessonStorage(working, register, true);
        Assert.Equal(0, recovered.Open().Revision);
    }

    public void Dispose() => root.Delete(true);
}
