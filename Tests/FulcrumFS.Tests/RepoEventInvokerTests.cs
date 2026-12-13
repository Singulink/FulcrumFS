using System.Runtime.CompilerServices;

namespace FulcrumFS;

// The call of each subscriber of a handler on its own: one that throws does not keep the event from the subscribers after it, what each throws is
// collected, and a call's own event throws what was collected once every subscriber has been called.
[PrefixTestClass]
public sealed class RepoEventInvokerTests
{
    [TestMethod]
    public void InvokeEach_CallsEverySubscriberInTheOrderItWasAdded_AndCollectsWhatEachThrows()
    {
        var called = new List<string>();
        var first = new InvalidOperationException("first");
        var second = new InvalidOperationException("second");

        Action<int>? handler = n => called.Add($"a {n}");
        handler += _ => throw first;
        handler += n => called.Add($"b {n}");
        handler += _ => throw second;
        handler += n => called.Add($"c {n}");

        List<Exception>? thrown = null;
        RepoEventInvoker.InvokeEach(handler, 1, ref thrown);
        RepoEventInvoker.InvokeEach(handler, 2, ref thrown);

        called.ShouldBe(["a 1", "b 1", "c 1", "a 2", "b 2", "c 2"]);
        thrown.ShouldBe([first, second, first, second]);
    }

    [TestMethod]
    public void InvokeEach_OfAHandlerOfAnyDelegateType_OrOfTwoArguments_CallsEachSubscriberOnItsOwn()
    {
        var called = new List<string>();
        var thrown = new InvalidOperationException();

        EventHandler<string>? custom = (_, e) => throw thrown;
        custom += (sender, e) => called.Add($"{sender} {e}");

        Action<string, int>? two = (_, _) => throw thrown;
        two += (s, n) => called.Add($"{s} {n}");

        List<Exception>? collected = null;
        RepoEventInvoker.InvokeEach(custom, (Sender: "sender", Args: "args"), static (subscriber, a) => subscriber(a.Sender, a.Args), ref collected);
        RepoEventInvoker.InvokeEach(two, "two", 2, ref collected);

        called.ShouldBe(["sender args", "two 2"]);
        collected.ShouldBe([thrown, thrown]);
    }

    [TestMethod]
    public void InvokeEach_NoHandler_OrNoSubscriberThatThrows_CollectsNothing()
    {
        int calls = 0;
        Action<int>? handler = _ => calls++;

        List<Exception>? thrown = null;
        RepoEventInvoker.InvokeEach<int>(null, 1, ref thrown);
        RepoEventInvoker.InvokeEach(handler, 1, ref thrown);

        (calls, thrown).ShouldBe((1, null));
        Should.NotThrow(() => RepoEventInvoker.ThrowIfAny(thrown));
    }

    [TestMethod]
    public void ThrowIfAny_OneException_ThrowsItAsItself_WithTheStackItWasThrownWith()
    {
        List<Exception>? thrown = null;
        RepoEventInvoker.InvokeEach<int>(_ => ThrowFromHandler(), 1, ref thrown);

        var caught = Should.Throw<InvalidOperationException>(() => RepoEventInvoker.ThrowIfAny(thrown));

        caught.ShouldBeSameAs(thrown![0]);
        caught.StackTrace.ShouldNotBeNull().ShouldContain(nameof(ThrowFromHandler));
    }

    [TestMethod]
    public void ThrowIfAny_SeveralExceptions_ThrowsThemAsOneAggregate_InTheOrderTheyWereThrown()
    {
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");

        var caught = Should.Throw<AggregateException>(() => RepoEventInvoker.ThrowIfAny([first, second]));

        caught.InnerExceptions.ShouldBe([first, second]);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowFromHandler() => throw new InvalidOperationException("The handler failed.");
}
