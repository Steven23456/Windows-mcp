using FluentAssertions;
using WindowsMcp.Abstractions.Models;
using WindowsMcp.Services;
using Xunit;

namespace WindowsMcp.Tests.Services;

[Trait("Category", "Unit")]
public class EventRingBufferTests
{
    private static WatchEvent Ev(string p) => new("changed", p, DateTime.UtcNow);

    [Fact]
    public void Add_within_capacity_keeps_all_and_drops_none()
    {
        var b = new EventRingBuffer(5);
        b.Add(Ev("a")); b.Add(Ev("b"));
        b.Count.Should().Be(2);
        b.Dropped.Should().Be(0);
    }

    [Fact]
    public void Add_beyond_capacity_drops_oldest_and_counts_it()
    {
        var b = new EventRingBuffer(2);
        b.Add(Ev("a")); b.Add(Ev("b")); b.Add(Ev("c")); // "a" dropped

        b.Count.Should().Be(2);
        b.Dropped.Should().Be(1);
        b.Drain(10).Select(e => e.Path).Should().Equal("b", "c");
    }

    [Fact]
    public void Drain_returns_fifo_and_removes()
    {
        var b = new EventRingBuffer(10);
        b.Add(Ev("a")); b.Add(Ev("b")); b.Add(Ev("c"));

        b.Drain(2).Select(e => e.Path).Should().Equal("a", "b");
        b.Count.Should().Be(1);
        b.Drain(0).Select(e => e.Path).Should().Equal("c"); // max<=0 drains the rest
        b.Count.Should().Be(0);
    }

    // ---- P3 (WMCP-06): DrainReportingDrops -------------------------------------------------------

    private const string Root = @"C:\watched";

    [Fact]
    public void DrainReportingDrops_with_no_drops_adds_no_entry()
    {
        var b = new EventRingBuffer(5);
        b.Add(Ev("a")); b.Add(Ev("b"));

        var batch = b.DrainReportingDrops(10, Root);

        batch.Select(e => e.Kind).Should().Equal("changed", "changed");
        batch.Select(e => e.Path).Should().Equal("a", "b");
    }

    /// <summary>
    /// The synthetic entry leads the batch, is a <c>dropped</c> on the session root, and its Count is
    /// the number of events the ring dropped since the last report.
    /// </summary>
    [Fact]
    public void DrainReportingDrops_leads_with_one_dropped_entry_on_the_root()
    {
        var b = new EventRingBuffer(2);
        b.Add(Ev("a")); b.Add(Ev("b")); b.Add(Ev("c")); b.Add(Ev("d")); // a and b dropped

        var batch = b.DrainReportingDrops(10, Root);

        batch.Should().HaveCount(3);
        batch[0].Kind.Should().Be("dropped");
        batch[0].Path.Should().Be(Root, "the entry names the watched root, not a file");
        batch[0].Count.Should().Be(2);
        batch.Skip(1).Select(e => e.Path).Should().Equal("c", "d");
    }

    /// <summary>Decision: the dropped entry does not take one of the <c>max</c> slots.</summary>
    [Fact]
    public void Dropped_entry_is_not_counted_against_max()
    {
        var b = new EventRingBuffer(3);
        foreach (var p in new[] { "a", "b", "c", "d", "e" }) b.Add(Ev(p)); // a and b dropped

        var batch = b.DrainReportingDrops(2, Root);

        batch.Should().HaveCount(3, "the entry plus max (2) events");
        batch[0].Kind.Should().Be("dropped");
        batch.Skip(1).Select(e => e.Path).Should().Equal("c", "d");
        b.Count.Should().Be(1, "e is still buffered for the next poll");
    }

    /// <summary>
    /// Drops are reported once: the next call has no entry, and a later report counts only the drops
    /// since the previous one — while <see cref="EventRingBuffer.Dropped"/> stays the running total.
    /// </summary>
    [Fact]
    public void Drops_are_reported_once_and_only_new_drops_after_that()
    {
        var b = new EventRingBuffer(1);
        b.Add(Ev("a")); b.Add(Ev("b")); b.Add(Ev("c")); // a, b dropped

        b.DrainReportingDrops(10, Root)[0].Count.Should().Be(2);
        b.DrainReportingDrops(10, Root).Should().BeEmpty("the drops were already reported and nothing is buffered");

        b.Add(Ev("d")); b.Add(Ev("e")); // d dropped
        var later = b.DrainReportingDrops(10, Root);

        later.Should().HaveCount(2);
        later[0].Kind.Should().Be("dropped");
        later[0].Count.Should().Be(1, "only the drop since the last report");
        later[1].Path.Should().Be("e");
        b.Dropped.Should().Be(3, "Dropped is the total since the buffer was made");
    }

    /// <summary>Drops not yet reported are reported even when no event is left to drain.</summary>
    [Fact]
    public void Drops_are_reported_even_when_nothing_is_buffered()
    {
        var b = new EventRingBuffer(1);
        b.Add(Ev("a")); b.Add(Ev("b")); // a dropped
        b.Drain(0);

        var batch = b.DrainReportingDrops(10, Root);

        batch.Should().ContainSingle().Which.Should().Match<WatchEvent>(e => e.Kind == "dropped" && e.Count == 1);
    }

    /// <summary>
    /// Under concurrent adds and drains, every event is accounted for exactly once: drained, or
    /// counted in exactly one dropped entry. A report that raced an Add would lose or double a drop.
    /// </summary>
    [Fact]
    public async Task Every_event_is_drained_or_reported_once_under_concurrency()
    {
        const int Writers = 4, PerWriter = 20_000;
        var b = new EventRingBuffer(16);
        long drained = 0, reported = 0;
        using var done = new CancellationTokenSource();

        void Account(WatchEvent[] batch)
        {
            foreach (var e in batch)
            {
                if (e.Kind == "dropped") reported += e.Count ?? 0;
                else drained++;
            }
        }

        var reader = Task.Run(() =>
        {
            while (!done.IsCancellationRequested) Account(b.DrainReportingDrops(5, Root));
        });
        var writers = Enumerable.Range(0, Writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < PerWriter; i++) b.Add(Ev($"{w}-{i}"));
        })).ToArray();

        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(60));
        done.Cancel();
        await reader.WaitAsync(TimeSpan.FromSeconds(60));
        Account(b.DrainReportingDrops(0, Root));

        (drained + reported).Should().Be(Writers * PerWriter);
        reported.Should().Be(b.Dropped);
    }
}
