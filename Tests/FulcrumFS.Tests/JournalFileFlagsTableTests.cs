using FulcrumFS.Journal;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class JournalFileFlagsTableTests
{
    private const JournalFileFlags Pending = JournalFileFlags.PendingDeletion;
    private const JournalFileFlags Indeterminate = JournalFileFlags.Indeterminate;

    [TestMethod]
    [DataRow(1)]
    [DataRow(255)]
    [DataRow(5_000)]
    public void Table_GivesEachFileTheFlagsThatWereAddedForIt_InAnyOrder(int count)
    {
        // Seeded, so that a failure can be made again.
        var random = new Random(count);
        var expected = new Dictionary<Guid, JournalFileFlags>();
        var table = new JournalFileFlagsTable();
        var added = new List<(Guid File, JournalFileFlags Flag)>();

        for (int i = 0; i < count; i++)
        {
            var file = NewFile(random);

            // Once, twice with the same flag, or with each of the two.
            switch (i % 4)
            {
                case 0:
                    added.Add((file, Pending));
                    break;
                case 1:
                    added.Add((file, Indeterminate));
                    break;
                case 2:
                    added.AddRange([(file, Pending), (file, Pending)]);
                    break;
                default:
                    added.AddRange([(file, Indeterminate), (file, Pending), (file, Indeterminate)]);
                    break;
            }
        }

        var order = added.ToArray();
        random.Shuffle(order);

        foreach (var (file, flag) in order)
        {
            table.Add(file, flag);
            expected[file] = expected.GetValueOrDefault(file) | flag;
        }

        table.Complete();

        table.Files.ToArray().ShouldBe(expected.Keys.Order());
        expected.ShouldAllBe(entry => table.Get(entry.Key) == entry.Value);

        for (int i = 0; i < 100; i++)
            table.Get(NewFile(random)).ShouldBe(JournalFileFlags.None);
    }

    [TestMethod]
    public void EmptyTable_GivesNoFlag()
    {
        var table = new JournalFileFlagsTable();

        table.EnsureRoom(0);
        table.Complete();

        table.Files.Length.ShouldBe(0);
        table.Get(Guid.NewGuid()).ShouldBe(JournalFileFlags.None);
    }

    [TestMethod]
    public void Table_TakesNothingOnceItIsComplete_AndAnswersNothingBefore()
    {
        var table = new JournalFileFlagsTable();
        var file = Guid.NewGuid();

        table.EnsureRoom(10);
        table.Add(file, Pending);

        Should.Throw<InvalidOperationException>(() => table.Get(file));
        Should.Throw<InvalidOperationException>(() => table.Files.Length);

        table.Complete();
        table.Complete();

        table.Get(file).ShouldBe(Pending);
        Should.Throw<InvalidOperationException>(() => table.Add(file, Indeterminate));
        table.Get(file).ShouldBe(Pending);
    }

    private static Guid NewFile(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);

        return new Guid(bytes);
    }
}
