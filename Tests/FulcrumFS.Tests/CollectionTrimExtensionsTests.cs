using FulcrumFS.Utilities;
using Singulink.Collections;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class CollectionTrimExtensionsTests
{
    private const int Peak = 20_000;
    private const int Left = 100;

    // Nothing up to this capacity is ever given back.
    private const int Floor = 4096;

    [TestMethod]
    public void ClearAndTrim_AfterAPeak_GivesTheCapacityBack()
    {
        var list = Enumerable.Range(0, Peak).ToList();
        var set = Enumerable.Range(0, Peak).ToHashSet();
        var dictionary = Enumerable.Range(0, Peak).ToDictionary(i => i);
        var grouped = NewGroupedSet();

        list.ClearAndTrim();
        set.ClearAndTrim();
        dictionary.ClearAndTrim();
        grouped.ClearAndTrim();

        list.ShouldBeEmpty();
        set.ShouldBeEmpty();
        dictionary.ShouldBeEmpty();
        grouped.ItemCount.ShouldBe(0);

        list.Capacity.ShouldBeLessThan(Floor);
        set.Capacity.ShouldBeLessThan(Floor);
        dictionary.Capacity.ShouldBeLessThan(Floor);
        grouped.GroupCapacity.ShouldBeLessThan(Floor);
        grouped.ItemCapacity.ShouldBeLessThan(Floor);
    }

    [TestMethod]
    public void TrimAfterPeak_WithFewItemsLeft_GivesTheCapacityBackAndKeepsThem()
    {
        var list = Enumerable.Range(0, Peak).ToList();
        var set = Enumerable.Range(0, Peak).ToHashSet();
        var dictionary = Enumerable.Range(0, Peak).ToDictionary(i => i);
        var grouped = NewGroupedSet();

        list.RemoveRange(Left, Peak - Left);

        for (int i = Left; i < Peak; i++)
        {
            set.Remove(i);
            dictionary.Remove(i);
            grouped.RemoveGroup(i);
        }

        list.TrimAfterPeak();
        set.TrimAfterPeak();
        dictionary.TrimAfterPeak();
        grouped.TrimAfterPeak();

        list.Capacity.ShouldBeLessThan(Floor);
        set.Capacity.ShouldBeLessThan(Floor);
        dictionary.Capacity.ShouldBeLessThan(Floor);
        grouped.GroupCapacity.ShouldBeLessThan(Floor);
        grouped.ItemCapacity.ShouldBeLessThan(Floor);

        int[] left = [.. Enumerable.Range(0, Left)];

        list.ShouldBe(left);
        set.ShouldBe(left, ignoreOrder: true);
        dictionary.Keys.ShouldBe(left, ignoreOrder: true);
        grouped.Items.ShouldBe(left, ignoreOrder: true);
        grouped.Contains(7, 7).ShouldBeTrue();
    }

    [TestMethod]
    [DataRow(Floor, 0)]
    [DataRow(Peak, Peak / 4)]
    public void TrimAfterPeak_BelowTheFloorOrWithAQuarterInUse_KeepsTheCapacity(int capacity, int count)
    {
        var list = new List<int>(capacity);
        list.AddRange(Enumerable.Range(0, count));

        list.TrimAfterPeak();

        list.Capacity.ShouldBe(capacity);
        list.Count.ShouldBe(count);
    }

    // Each item in a group of its own, so that the groups and the items have the same peak.
    private static GroupedSet<object, int> NewGroupedSet()
    {
        var set = new GroupedSet<object, int>();

        for (int i = 0; i < Peak; i++)
            set.Add(i, i);

        return set;
    }
}
