using System.Diagnostics;
using Altinn.DialogportenAdapter.WebApi.Common.Extensions;
using AwesomeAssertions;

namespace Altinn.DialogportenAdapter.Unit.Tests.Common.Extensions;

public class TaskExtentionsTest
{
    private const int HangTimeout = 10_000;

    [Fact(Timeout = HangTimeout)]
    public async Task GetAwaiter_Should_Throw_If_Ex_Happens_After_OK()
    {
        var first = Pending();
        var second = Pending();
        var combined = AwaitTuple(first.Task, second.Task);

        second.SetResult("");
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        first.SetException(new ArgumentException());

        await Assert.ThrowsAsync<ArgumentException>(() => combined);
    }

    [Fact(Timeout = HangTimeout)]
    public async Task GetAwaiter_Should_Throw_If_Ex_Happens_Before_OK()
    {
        var first = Pending();
        var second = Pending();
        var combined = AwaitTuple(first.Task, second.Task);

        first.SetException(new ArgumentException());
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        second.SetResult("");

        await Assert.ThrowsAsync<ArgumentException>(() => combined);
    }

    [Fact(Timeout = HangTimeout)]
    public async Task GetAwaiter_Should_Throw_If_Ex_Is_Last_Argument_And_Happens_After_OK()
    {
        var first = Pending();
        var second = Pending();
        var combined = AwaitTuple(first.Task, second.Task);

        first.SetResult("");
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        second.SetException(new ArgumentException());

        await Assert.ThrowsAsync<ArgumentException>(() => combined);
    }

    [Fact(Timeout = HangTimeout)]
    public async Task GetAwaiter_Should_Throw_If_Ex_Is_Last_Argument_And_Happens_Before_OK()
    {
        var first = Pending();
        var second = Pending();
        var combined = AwaitTuple(first.Task, second.Task);

        second.SetException(new ArgumentException());
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        first.SetResult("");

        await Assert.ThrowsAsync<ArgumentException>(() => combined);
    }

    [Fact(Timeout = HangTimeout)]
    public async Task GetAwaiter_Should_Throw_Ex_With_Fastest_InnerType_Even_If_First_Argument()
    {
        var first = Pending();
        var second = Pending();
        var combined = AwaitTuple(first.Task, second.Task);

        first.SetException(new ArgumentException());
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        second.SetException(new UnreachableException());

        var ex = await Assert.ThrowsAsync<AggregateException>(() => combined);
        ex.InnerException.Should().BeOfType<ArgumentException>();
        ex.InnerExceptions.Count.Should().Be(2);
        ex.InnerExceptions[0].Should().BeOfType<ArgumentException>();
        ex.InnerExceptions[1].Should().BeOfType<UnreachableException>();
    }

    [Fact(Timeout = HangTimeout)]
    public async Task GetAwaiter_Should_Throw_Ex_With_Fastest_InnerType_Even_If_Last_Argument()
    {
        var first = Pending();
        var second = Pending();
        var combined = AwaitTuple(first.Task, second.Task);

        second.SetException(new UnreachableException());
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        first.SetException(new ArgumentException());

        var ex = await Assert.ThrowsAsync<AggregateException>(() => combined);
        ex.InnerException.Should().BeOfType<UnreachableException>();
        ex.InnerExceptions.Count.Should().Be(2);
        ex.InnerExceptions[0].Should().BeOfType<UnreachableException>();
        ex.InnerExceptions[1].Should().BeOfType<ArgumentException>();
    }

    [Fact(Timeout = HangTimeout)]
    public async Task WithAggregatedExceptions_Should_Throw_Regular_Exception_If_Only_One_Fails()
    {
        var first = Pending();
        var second = Pending();
        var combined = Task.WhenAll(first.Task, second.Task).WithAggregatedExceptions();

        first.SetResult("");
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        second.SetException(new UnreachableException());

        await Assert.ThrowsAsync<UnreachableException>(() => combined);
    }

    [Fact(Timeout = HangTimeout)]
    public async Task WithAggregatedExceptions_Should_Throw_Regular_Exception_If_Only_One_Fails_As_Last_Argument()
    {
        var first = Pending();
        var second = Pending();
        var combined = Task.WhenAll(first.Task, second.Task).WithAggregatedExceptions();

        second.SetResult("");
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        first.SetException(new ArgumentException());

        await Assert.ThrowsAsync<ArgumentException>(() => combined);
    }

    [Fact(Timeout = HangTimeout)]
    public async Task WithAggregatedExceptions_Should_Throw_Exception_From_First_Argument_First()
    {
        var first = Pending();
        var second = Pending();
        var combined = Task.WhenAll(first.Task, second.Task).WithAggregatedExceptions();

        first.SetException(new ArgumentException());
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        second.SetException(new UnreachableException());

        var ex = await Assert.ThrowsAsync<AggregateException>(() => combined);
        ex.InnerException.Should().BeOfType<ArgumentException>();
        ex.InnerExceptions.Count.Should().Be(2);
        ex.InnerExceptions[0].Should().BeOfType<ArgumentException>();
        ex.InnerExceptions[1].Should().BeOfType<UnreachableException>();
    }

    [Fact(Timeout = HangTimeout)]
    public async Task WithAggregatedExceptions_Should_Throw_Exception_From_First_Argument_First_Even_If_Slower()
    {
        var first = Pending();
        var second = Pending();
        var combined = Task.WhenAll(first.Task, second.Task).WithAggregatedExceptions();

        second.SetException(new UnreachableException());
        combined.IsCompleted.Should().BeFalse("it waits for every task");
        first.SetException(new ArgumentException());

        var ex = await Assert.ThrowsAsync<AggregateException>(() => combined);
        ex.InnerException.Should().BeOfType<ArgumentException>();
        ex.InnerExceptions.Count.Should().Be(2);
        ex.InnerExceptions[0].Should().BeOfType<ArgumentException>();
        ex.InnerExceptions[1].Should().BeOfType<UnreachableException>();
    }

    private static async Task<(string, string)> AwaitTuple(Task<string> first, Task<string> second) =>
        await (first, second);

    // Without RunContinuationsAsynchronously, so completions reach the awaiter in the order the test sets them.
    private static TaskCompletionSource<string> Pending() => new();
}
