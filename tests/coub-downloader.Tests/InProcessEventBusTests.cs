using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoubDownloader.Infrastructure.Events;
using Xunit;

namespace CoubDownloader.Tests;

/// <summary>
/// Tests for the InProcessEventBus class.
/// </summary>
public class InProcessEventBusTests
{
    private sealed class TestEvent : DomainEvent
    {
    }

    private sealed class RecordingHandler<TEvent> : IEventHandler<TEvent> where TEvent : DomainEvent
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task HandleAsync(TEvent @event)
        {
            Interlocked.Increment(ref _count);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingHandler : IEventHandler<TestEvent>
    {
        public Task HandleAsync(TestEvent @event) => throw new InvalidOperationException("boom");
    }

    /// <summary>
    /// Tests that a subscribed handler receives a published event.
    /// </summary>
    [Fact]
    public async Task PublishAsync_ShouldInvokeSubscribedHandler()
    {
        var bus = new InProcessEventBus();
        var handler = new RecordingHandler<TestEvent>();
        bus.Subscribe<TestEvent>(handler);

        await bus.PublishAsync(new TestEvent());

        Assert.Equal(1, handler.Count);
    }

    /// <summary>
    /// Tests that a handler removed with Unsubscribe no longer receives events.
    /// </summary>
    [Fact]
    public async Task PublishAsync_ShouldNotInvokeUnsubscribedHandler()
    {
        var bus = new InProcessEventBus();
        var handler = new RecordingHandler<TestEvent>();
        bus.Subscribe<TestEvent>(handler);
        bus.Unsubscribe<TestEvent>(handler);

        await bus.PublishAsync(new TestEvent());

        Assert.Equal(0, handler.Count);
    }

    /// <summary>
    /// Tests that unsubscribing one handler leaves other handlers for the same event type registered.
    /// </summary>
    [Fact]
    public async Task Unsubscribe_ShouldKeepOtherHandlersForSameEvent()
    {
        var bus = new InProcessEventBus();
        var removed = new RecordingHandler<TestEvent>();
        var kept = new RecordingHandler<TestEvent>();
        bus.Subscribe<TestEvent>(removed);
        bus.Subscribe<TestEvent>(kept);

        bus.Unsubscribe<TestEvent>(removed);
        await bus.PublishAsync(new TestEvent());

        Assert.Equal(0, removed.Count);
        Assert.Equal(1, kept.Count);
    }

    /// <summary>
    /// Tests that every handler subscribed to the same event type runs.
    /// </summary>
    [Fact]
    public async Task PublishAsync_ShouldInvokeAllHandlersForSameEventType()
    {
        var bus = new InProcessEventBus();
        var first = new RecordingHandler<TestEvent>();
        var second = new RecordingHandler<TestEvent>();
        bus.Subscribe<TestEvent>(first);
        bus.Subscribe<TestEvent>(second);

        await bus.PublishAsync(new TestEvent());

        Assert.Equal(1, first.Count);
        Assert.Equal(1, second.Count);
    }

    /// <summary>
    /// Tests that a handler throwing does not prevent the other handlers from running, and that the failure is surfaced.
    /// </summary>
    [Fact]
    public async Task PublishAsync_ShouldInvokeRemainingHandlersWhenOneThrows()
    {
        var bus = new InProcessEventBus();
        var survivor = new RecordingHandler<TestEvent>();
        bus.Subscribe<TestEvent>(new ThrowingHandler());
        bus.Subscribe<TestEvent>(survivor);

        var ex = await Assert.ThrowsAsync<AggregateException>(() => bus.PublishAsync(new TestEvent()));

        Assert.Equal(1, survivor.Count);
        Assert.Single(ex.InnerExceptions);
        Assert.IsType<InvalidOperationException>(ex.InnerExceptions[0]);
    }

    /// <summary>
    /// Tests that publishing an event with no subscribers completes without error.
    /// </summary>
    [Fact]
    public async Task PublishAsync_WithNoSubscribers_ShouldComplete()
    {
        var bus = new InProcessEventBus();

        await bus.PublishAsync(new TestEvent());
    }

    /// <summary>
    /// Tests that concurrent subscribe, unsubscribe and publish calls do not throw.
    /// </summary>
    [Fact]
    public async Task ConcurrentSubscribeUnsubscribeAndPublish_ShouldNotThrow()
    {
        var bus = new InProcessEventBus();
        var handlers = Enumerable.Range(0, 200).Select(_ => new RecordingHandler<TestEvent>()).ToList();

        var subscriber = Task.Run(() =>
        {
            foreach (var handler in handlers)
            {
                bus.Subscribe<TestEvent>(handler);
            }
        });

        var unsubscriber = Task.Run(() =>
        {
            foreach (var handler in handlers)
            {
                bus.Unsubscribe<TestEvent>(handler);
            }
        });

        var publishers = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(async () =>
            {
                for (var i = 0; i < 200; i++)
                {
                    await bus.PublishAsync(new TestEvent());
                }
            }))
            .ToList();

        await Task.WhenAll(publishers.Append(subscriber).Append(unsubscriber));
    }
}
