using System;
using System.IO;
using System.Linq;
using System.Threading;
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed class PortableScalarRoundContractsTests
{
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void ScalarFrontierPreparesFullyAndCommitsInContextOrder(bool parallel, int contexts)
    {
        using var c = new PortableTemporalCoordinator();
        for (int i = 0; i < contexts; i++) c.CreateContext();
        int before = c.Events.Count;
        int prepared = 0;
        var state = c.RunScalarRound(key =>
        {
            Assert.Equal(before, c.Events.Count);
            Interlocked.Increment(ref prepared);
            return key;
        }, (key, proposal) =>
        {
            Assert.Equal(contexts, Volatile.Read(ref prepared));
            Assert.Equal(key, proposal);
            c.TerminateScalar(key);
        }, parallel);
        Assert.Equal(PortableRoundState.Terminated, state);
        Assert.Equal(0, c.LiveCount);
        Assert.Equal(Enumerable.Range(1, contexts).Select(i => (ulong)i),
            c.Events.Skip(before).Select(e => e.Id.Context.Ordinal));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(false, 3)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    public void ScalarCommitRejectsInvalidPrimaryAndAborts(bool parallel, int fault)
    {
        using var c = new PortableTemporalCoordinator();
        c.CreateContext();
        // Wrong-context publication deliberately exercises the trusted bridge
        // guard, bypassing normal coordinator methods which reject foreign keys.
        PortableRuntimeContextId other = fault == 2 ? c.CreateContext() : default;
        int before = c.Events.Count;
        var error = Record.Exception(() => c.RunScalarRound(key => key, (key, _) =>
        {
            switch (fault)
            {
                case 0: break;
                case 1:
                    c.RecordSourceFault(key);
                    c.RecordSourceFault(key);
                    break;
                case 2:
                    c.Publication.Publish(new PortableTemporalEffect(c.Identity.AllocateEffect(other),
                        PortableTemporalEffectKind.Yield, key.Round, 0, []));
                    break;
                case 3: throw new IOException("Synthetic commit failure.");
            }
        }, parallel));
        if (fault == 3) Assert.IsType<IOException>(error);
        else Assert.IsType<InvalidDataException>(error);
        Assert.Equal(before + (fault == 1 ? 2 : fault == 2 ? 1 : 0), c.Events.Count);
        Assert.Throws<InvalidOperationException>(() => c.RunScalarRound(key => key,
            (key, _) => c.TerminateScalar(key), parallel));
        // Disposal at scope exit also checks that the round was unwound.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScalarPreparationFailureDoesNotCommitAnyWorker(bool parallel)
    {
        using var c = new PortableTemporalCoordinator();
        c.CreateContext();
        var second = c.CreateContext();
        int before = c.Events.Count;
        int commits = 0;
        var error = Record.Exception(() => c.RunScalarRound(key =>
        {
            if (key.Context == second) throw new IOException("Synthetic preparation failure.");
            return key;
        }, (key, _) =>
        {
            commits++;
            c.TerminateScalar(key);
        }, parallel));
        if (parallel) Assert.IsType<AggregateException>(error);
        else Assert.IsType<IOException>(error);
        Assert.Equal(0, commits);
        Assert.Equal(before, c.Events.Count);
        Assert.Throws<InvalidOperationException>(() => c.RunScalarRound(key => key,
            (key, _) => c.TerminateScalar(key), parallel));
    }
}
