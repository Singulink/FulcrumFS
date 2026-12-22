using Singulink.Collections;

namespace FulcrumFS.Utilities;

/// <summary>
/// Gives back the memory of a long-lived collection once a peak of load has passed. Clearing a collection, or taking its items out, leaves it with the
/// capacity that it grew to.
/// </summary>
/// <remarks>
/// <para>
/// A collection is trimmed when its capacity is far above its use: above a floor of a few thousand entries, below which there is nothing worth giving
/// back, while less than a quarter of it is in use. Between the two bounds a collection grows and shrinks without being trimmed, so one whose use goes up
/// and down does not give memory back that it needs again at once.</para>
/// <para>
/// A trim copies what the collection holds, and is made where a peak is known to be over: at the end of a housekeeping run, or in the session start that
/// empties the collection. It is not made at each item that is taken out.</para>
/// </remarks>
internal static class CollectionTrimExtensions
{
    // The largest capacity that is never given back, in entries.
    private const int CapacityFloor = 4096;

    /// <summary>
    /// Gives back the capacity of a list if it is far above its use.
    /// </summary>
    public static void TrimAfterPeak<T>(this List<T> list)
    {
        if (IsFarAboveUse(list.Capacity, list.Count))
            list.TrimExcess();
    }

    /// <summary>
    /// Gives back the capacity of a set if it is far above its use.
    /// </summary>
    public static void TrimAfterPeak<T>(this HashSet<T> set)
    {
        if (IsFarAboveUse(set.Capacity, set.Count))
            set.TrimExcess();
    }

    /// <summary>
    /// Gives back the capacity of a dictionary if it is far above its use.
    /// </summary>
    public static void TrimAfterPeak<TKey, TValue>(this Dictionary<TKey, TValue> dictionary) where TKey : notnull
    {
        if (IsFarAboveUse(dictionary.Capacity, dictionary.Count))
            dictionary.TrimExcess();
    }

    /// <summary>
    /// Gives back the capacities of a grouped set if that for its groups or that for its items is far above its use.
    /// </summary>
    public static void TrimAfterPeak<TKey, TItem>(this GroupedSet<TKey, TItem> set) where TKey : notnull where TItem : notnull
    {
        if (IsFarAboveUse(set.GroupCapacity, set.Count) || IsFarAboveUse(set.ItemCapacity, set.ItemCount))
            set.TrimExcess();
    }

    /// <summary>
    /// Empties a list, and gives back its capacity if that is above the floor.
    /// </summary>
    public static void ClearAndTrim<T>(this List<T> list)
    {
        list.Clear();
        list.TrimAfterPeak();
    }

    /// <summary>
    /// Empties a set, and gives back its capacity if that is above the floor.
    /// </summary>
    public static void ClearAndTrim<T>(this HashSet<T> set)
    {
        set.Clear();
        set.TrimAfterPeak();
    }

    /// <summary>
    /// Empties a dictionary, and gives back its capacity if that is above the floor.
    /// </summary>
    public static void ClearAndTrim<TKey, TValue>(this Dictionary<TKey, TValue> dictionary) where TKey : notnull
    {
        dictionary.Clear();
        dictionary.TrimAfterPeak();
    }

    /// <summary>
    /// Empties a grouped set, and gives back its capacities if one of them is above the floor.
    /// </summary>
    public static void ClearAndTrim<TKey, TItem>(this GroupedSet<TKey, TItem> set) where TKey : notnull where TItem : notnull
    {
        set.Clear();
        set.TrimAfterPeak();
    }

    private static bool IsFarAboveUse(int capacity, int count) => capacity > CapacityFloor && count < capacity / 4;
}
