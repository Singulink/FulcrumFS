using System.Runtime.ExceptionServices;

namespace FulcrumFS;

/// <summary>
/// Calls the subscribers of an event handler each on its own, so that one that throws does not keep the event from the subscribers after it (the
/// plan's 15.1), with the two ways that the rule of an event needs for what they throw: collected, for an event whose exceptions are caught, and
/// thrown once every subscriber has been called, for an event that is the call's own.
/// </summary>
/// <remarks>
/// <para>
/// A handler is a delegate that may combine several subscribers, and so is a public event of the repository. Invoked as one delegate, the first
/// subscriber that throws would keep the event from every subscriber after it. Here each is called in the order it was added, and what each throws is
/// added to a list: a queued event lists each in the next run's result, and a call's own event throws them with <see cref="ThrowIfAny"/>.</para>
/// <para>
/// Nothing is allocated for the call of a handler, however many subscribers it has, unless one throws.</para>
/// </remarks>
internal static class RepoEventInvoker
{
    /// <summary>
    /// Calls each subscriber of a handler of any delegate type on its own, and adds what each throws to a list. A handler that is
    /// <see langword="null"/> calls nothing.
    /// </summary>
    /// <typeparam name="THandler">The type of the handler's delegate.</typeparam>
    /// <typeparam name="TArgs">The type of what the subscribers are called with.</typeparam>
    /// <param name="handler">The handler.</param>
    /// <param name="args">What the subscribers are called with.</param>
    /// <param name="invoke">The call of one subscriber with the arguments: a static lambda, so that nothing is allocated for it.</param>
    /// <param name="thrown">The list that what a subscriber throws is added to, created at the first.</param>
    public static void InvokeEach<THandler, TArgs>(THandler? handler, TArgs args, Action<THandler, TArgs> invoke, ref List<Exception>? thrown)
        where THandler : Delegate
    {
        if (handler is null)
            return;

        foreach (var subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try
            {
                invoke(subscriber, args);
            }
            catch (Exception ex)
            {
                (thrown ??= []).Add(ex);
            }
        }
    }

    /// <summary>
    /// Calls each subscriber of a handler on its own, and adds what each throws to a list (see
    /// <see cref="InvokeEach{THandler, TArgs}(THandler, TArgs, Action{THandler, TArgs}, ref List{Exception})"/>).
    /// </summary>
    public static void InvokeEach<T>(Action<T>? handler, T info, ref List<Exception>? thrown)
    {
        InvokeEach(handler, info, static (subscriber, info) => subscriber(info), ref thrown);
    }

    /// <summary>
    /// Calls each subscriber of a handler on its own, and adds what each throws to a list (see
    /// <see cref="InvokeEach{THandler, TArgs}(THandler, TArgs, Action{THandler, TArgs}, ref List{Exception})"/>).
    /// </summary>
    public static void InvokeEach<T1, T2>(Action<T1, T2>? handler, T1 arg1, T2 arg2, ref List<Exception>? thrown)
    {
        InvokeEach(handler, (Arg1: arg1, Arg2: arg2), static (subscriber, args) => subscriber(args.Arg1, args.Arg2), ref thrown);
    }

    /// <summary>
    /// Calls each subscriber of a public event of a repository on its own, with the repository that raises it and what it reports, and adds what each
    /// throws to a list (see <see cref="InvokeEach{THandler, TArgs}(THandler, TArgs, Action{THandler, TArgs}, ref List{Exception})"/>).
    /// </summary>
    public static void InvokeEach<TRepository, TInfo>(
        RepoEventHandler<TRepository, TInfo>? handler, TRepository repository, TInfo info, ref List<Exception>? thrown)
    {
        InvokeEach(handler, (Repository: repository, Info: info), static (subscriber, args) => subscriber(args.Repository, args.Info), ref thrown);
    }

    /// <summary>
    /// Throws what the subscribers of a call's own event threw, once every one of them has been called: one exception as itself, with the stack it
    /// was thrown with, and several as an <see cref="AggregateException"/> of them in the order they were thrown. Returns if none threw.
    /// </summary>
    public static void ThrowIfAny(List<Exception>? thrown)
    {
        if (thrown is null)
            return;

        if (thrown.Count is 1)
            ExceptionDispatchInfo.Throw(thrown[0]);

        throw new AggregateException(thrown);
    }
}
