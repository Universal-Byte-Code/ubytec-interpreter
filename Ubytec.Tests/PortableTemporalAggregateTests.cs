using Ubytec.Language.Operations;
using Ubytec.Language.Portable;
using Ubytec.Language.Syntax.TypeSystem;
using Xunit;
using static Ubytec.Language.Syntax.TypeSystem.Types;
using Step = Ubytec.Language.Portable.PortableAggregateContract.Step;

namespace Ubytec.Tests;

public sealed class PortableTemporalAggregateTests
{
    private static readonly Guid Binder = EntityDomain.SourceBinder("M");
    private static readonly Guid Other = EntityDomain.SourceBinder("Other");
    private static readonly Step[] First = [new Step.Index(0)];
    private static readonly Step[] Second = [new Step.Index(1)];
    private const PortableSharedRights RW = PortableSharedRights.Read | PortableSharedRights.Write;
    private static PortableAggregateContract Contract() => PortableAggregateContract.Bind(
        StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Int32), 8), 2),
        new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());
    private static PortableSharedLocationId Admit(PortableTemporalCoordinator c, Guid medium, PortableAggregateContract contract) =>
        c.AdmitAggregate(medium, contract, contract.Encode([new(PrimitiveType.Int32, -1), new(PrimitiveType.Int32, 2)]));
    private static PortableAggregateRequest Write(PortableAggregateDesignation target, Step[] path, long value) =>
        new(PortableAggregateOperation.Write, target, path, new RuntimeCellValue(PrimitiveType.Int32, value));
    private static PortableAggregateRequest Read(PortableAggregateDesignation target, Step[] path) =>
        new(PortableAggregateOperation.Read, target, path);
    private static void Round(PortableTemporalCoordinator c, Func<PortableTurnKey, PortableAggregateRequest> prepare, bool parallel = false) =>
        c.RunScalarRound(prepare, (key, request) => { _ = c.CommitAggregate(key, request); }, parallel);

    [Fact]
    public void ConcurrentProjectionsCommitAgainstCurrentIndividualAndReplayExactly()
    {
        static PortableTemporalSnapshot Run(PortableTemporalCoordinator c, bool parallel)
        {
            var a = c.CreateContext(); var b = c.CreateContext();
            var contract = Contract();
            var bytes = contract.Encode([new(PrimitiveType.Int32, -1), new(PrimitiveType.Int32, 2)]);
            var id = c.AdmitAggregate(Guid.NewGuid(), contract, bytes);
            bytes[0] = 0; // Admission owns the validated content.
            var x = c.GrantAggregate(a, id, Binder, RW);
            var y = c.GrantAggregate(b, id, Other, RW);
            Assert.Equal(x.Location, y.Location);
            Round(c, k => k.Context == a ? Write(x, First, -73) : Write(y, Second, 42), parallel);
            var writes = c.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateWrite).ToArray();
            Assert.Equal(2, writes.Length);
            Assert.Equal(0UL, writes[0].Effect!.Aggregate!.BeforeVersion);
            Assert.Equal(2UL, writes[1].Effect!.Aggregate!.AfterVersion);
            Assert.Contains(writes[0].Id, writes[1].Effect!.Dependencies);
            var read = new Dictionary<PortableRuntimeContextId, long>();
            c.RunScalarRound(k => k.Context == a ? Read(x, Second) : Read(y, First),
                (k, request) => read.Add(k.Context, c.CommitAggregate(k, request)!.Value.Bits), parallel);
            Assert.Equal(42L, read[a]);
            Assert.Equal(-73L, read[b]);
            Assert.All(c.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateRead),
                e => Assert.Contains(writes[1].Id, e.Effect!.Dependencies));
            c.RunRound(k => new(k, PortableTurnKind.Terminate), parallel);
            return c.Capture();
        }
        using var serial = new PortableTemporalCoordinator();
        using var expected = Run(serial, false);
        using var replay = new PortableTemporalCoordinator(replay: expected.Observations);
        using var actual = Run(replay, true);
        replay.VerifyReplayComplete(expected);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("write")]
    [InlineData("retire")]
    [InlineData("binder")]
    [InlineData("medium")]
    [InlineData("contract")]
    [InlineData("type")]
    [InlineData("path")]
    [InlineData("secret")]
    [InlineData("foreign")]
    public void InvalidRequestsDoNotPublishAggregateEffects(string failure)
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(); var contract = Contract();
        var id = Admit(c, Guid.NewGuid(), contract);
        var rights = failure is "write" ? PortableSharedRights.Read :
            failure is "read" ? PortableSharedRights.Write : RW;
        var target = c.GrantAggregate(a, id, Binder, rights);
        int before = c.Events.Count;
        var request = failure switch
        {
            "read" => Read(target, First),
            "retire" => new(PortableAggregateOperation.Retire, target),
            "binder" => Read(target with { Domain = new(Other) }, First),
            "medium" => Read(target with { Medium = Guid.NewGuid() }, First),
            "contract" => Read(target with { Contract = new string('B', 64) }, First),
            "type" => new(PortableAggregateOperation.Write, target, First, new RuntimeCellValue(PrimitiveType.Bool, 1)),
            "path" => Read(target, [new Step.Index(2)]),
            "secret" => new(PortableAggregateOperation.Write, target, First,
                new RuntimeCellValue(PrimitiveType.Int32, 1, PortableEventVisibility.Secret)),
            "foreign" => Read(target with { Location = new(Guid.NewGuid(), id.Ordinal) }, First),
            _ => Write(target, First, 73)
        };
        Assert.Throws<InvalidDataException>(() => Round(c, _ => request));
        Assert.Equal(before, c.Events.Count);
    }

    [Fact]
    public void RetirementSharesScalarIdentityBudgetAndRetainsNoLiveContent()
    {
        using var c = new PortableTemporalCoordinator(maxLocations: 2);
        var a = c.CreateContext(); var contract = Contract();
        var scalar = c.CreateSharedLocation(1);
        var id = Admit(c, Guid.NewGuid(), contract);
        Assert.Equal(scalar.Ordinal + 1, id.Ordinal);
        Assert.Throws<InvalidDataException>(() => Admit(c, Guid.NewGuid(), contract));
        var target = c.GrantAggregate(a, id, Binder, RW | PortableSharedRights.Retire);
        Round(c, _ => Write(target, First, 73));
        var write = c.Events[^1];
        Round(c, _ => new(PortableAggregateOperation.Retire, target));
        var retirement = c.Events[^1];
        Assert.Contains(write.Id, retirement.Effect!.Dependencies);
        using var snapshot = c.Capture();
        Assert.DoesNotContain(snapshot.Resources, row => row.Contains("\"AggregateLocation\":"));
        Assert.Contains(snapshot.Resources, row => row.Contains("\"Retired\":true"));
        int before = c.Events.Count;
        Assert.Throws<InvalidDataException>(() => Round(c, _ => Read(target, First)));
        Assert.Equal(before, c.Events.Count);
    }

    [Fact]
    public void IdentityOnlyAndWriteOnlyDoNotConferReadAuthority()
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext();
        var id = Admit(c, Guid.NewGuid(), Contract());
        var target = c.GrantAggregate(a, id, Binder, PortableSharedRights.Write);
        Round(c, _ => Write(target, First, 73));
        Assert.Null(c.Events[^1].Effect!.Aggregate!.Before);
        Assert.Throws<InvalidDataException>(() => Round(c, _ => Read(target, First)));
    }

    [Fact]
    public void BinderCannotResolveToTwoAggregateMedia()
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(); var contract = Contract();
        var first = Admit(c, Guid.NewGuid(), contract);
        var second = Admit(c, Guid.NewGuid(), contract);
        _ = c.GrantAggregate(a, first, Binder, 0);
        Assert.Throws<InvalidDataException>(() => c.GrantAggregate(a, second, Binder, RW));
        _ = c.GrantAggregate(a, second, Other, RW);
    }

    private static PortableAggregateContract BoolContract() => PortableAggregateContract.Bind(
        StaticStorageLayout.ArrayOf(StaticStorageLayout.Scalar(new(PrimitiveType.Bool), 8), 1),
        new NominalTypeCatalog([]), new Dictionary<Guid, NominalTypeUse>());

    private static PortableAggregateCreationRequest Birth(PortableAggregateContract contract, long first = -1) =>
        new(Binder, contract, [new(PrimitiveType.Int32, first), new(PrimitiveType.Int32, 2)]);

    private static PortableAggregateDesignation Create(PortableTemporalCoordinator c, PortableAggregateCreationRequest request)
    {
        PortableAggregateDesignation? result = null;
        c.RunScalarRound(_ => request, (key, p) => result = c.CommitAggregateCreation(key, p), false);
        return result!;
    }

    [Fact]
    public void DynamicBirthsAreOrderedAndCausalAcrossParallelCreators()
    {
        static PortableTemporalSnapshot Run(PortableTemporalCoordinator c, bool parallel)
        {
            var a = c.CreateContext(); var b = c.CreateContext();
            var medium = Guid.NewGuid(); var contract = Contract();
            c.GrantAggregateCreation(a, medium, Binder, contract, RW, 1);
            c.GrantAggregateCreation(b, medium, Binder, contract, RW, 1);
            var results = new Dictionary<PortableRuntimeContextId, PortableAggregateDesignation>();
            c.RunScalarRound(k => Birth(contract, k.Context == a ? -73 : 42),
                (k, request) => results.Add(k.Context, c.CommitAggregateCreation(k, request)), parallel);
            Assert.Equal(1UL, results[a].Location.Ordinal);
            Assert.Equal(2UL, results[b].Location.Ordinal);
            var births = c.Events.Where(e => e.Effect?.Kind == PortableTemporalEffectKind.AggregateCreate).ToArray();
            Assert.Equal(2, births.Length);
            Assert.Equal(Convert.ToHexString(contract.Encode([new(PrimitiveType.Int32, -73), new(PrimitiveType.Int32, 2)])),
                births[0].Effect!.Aggregate!.InitialContent);
            c.RunScalarRound(k => Read(results[k.Context], First), (k, request) =>
            {
                var value = c.CommitAggregate(k, request);
                Assert.Equal(k.Context == a ? -73L : 42L, value!.Value.Bits);
                Assert.Contains(births[k.Context == a ? 0 : 1].Id, c.Events[^1].Effect!.Dependencies);
            }, parallel);
            c.RunRound(k => new(k, PortableTurnKind.Terminate), parallel);
            return c.Capture();
        }
        using var serial = new PortableTemporalCoordinator();
        using var expected = Run(serial, false);
        using var replay = new PortableTemporalCoordinator(replay: expected.Observations);
        using var actual = Run(replay, true);
        replay.VerifyReplayComplete(expected);
    }

    [Fact]
    public void AggregateCreationQuotaIsPerExactContractAndRetirementDoesNotRefund()
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(); var medium = Guid.NewGuid();
        var integers = Contract(); var boolean = BoolContract();
        c.GrantAggregateCreation(a, medium, Binder, integers, PortableSharedRights.Retire, 1);
        c.GrantAggregateCreation(a, medium, Binder, boolean, PortableSharedRights.Read, 1);
        var x = Create(c, Birth(integers));
        Round(c, _ => new(PortableAggregateOperation.Retire, x));
        var y = Create(c, new(Binder, boolean, [new(PrimitiveType.Bool, 1)]));
        Assert.Equal(x.Location.Ordinal + 1, y.Location.Ordinal);
        int before = c.Events.Count;
        Assert.Throws<InvalidDataException>(() => Create(c, Birth(integers)));
        Assert.Equal(before, c.Events.Count);
    }

    [Theory]
    [InlineData("ungranted")]
    [InlineData("contract")]
    [InlineData("binder")]
    [InlineData("identity-budget")]
    public void CreationDenialDoesNotPublishBirth(string failure)
    {
        using var c = new PortableTemporalCoordinator(maxLocations: 1);
        var a = c.CreateContext(); var medium = Guid.NewGuid(); var contract = Contract();
        if (failure != "ungranted")
            c.GrantAggregateCreation(a, medium, Binder, failure == "contract" ? BoolContract() : contract, 0, 1);
        if (failure == "identity-budget") _ = c.CreateSharedLocation(0);
        var request = failure == "binder" ? new PortableAggregateCreationRequest(Other, contract,
            [new(PrimitiveType.Int32, 1), new(PrimitiveType.Int32, 2)]) : Birth(contract);
        int before = c.Events.Count;
        Assert.Throws<InvalidDataException>(() => Create(c, request));
        Assert.Equal(before, c.Events.Count);
    }

    [Fact]
    public void ScalarAndAggregateAuthoritiesCannotDisagreeAboutMediumWitness()
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var contract = Contract();
        c.GrantTypedCreation(a, first, new(0, Binder, 0, 1));
        Assert.Throws<InvalidDataException>(() => c.GrantAggregateCreation(a, second, Binder, contract, RW, 1));
        var staticOther = Admit(c, second, contract);
        Assert.Throws<InvalidDataException>(() => c.GrantAggregate(a, staticOther, Binder, RW));
        c.GrantAggregateCreation(a, first, Binder, contract, RW, 1);
        c.GrantAggregateCreation(a, second, Other, contract, RW, 1);
        Assert.Throws<InvalidDataException>(() => c.GrantTypedDynamicResolution(a, first, new(0, Other, PortableSharedRights.Read)));
        c.GrantTypedDynamicResolution(a, second, new(0, Other, PortableSharedRights.Read));
        Assert.Throws<InvalidDataException>(() => c.BindTypedMedium(a, Other, first));
        c.BindTypedMedium(a, Other, second);
    }

    [Fact]
    public void CreationIdentityDoesNotConferReadAuthority()
    {
        using var c = new PortableTemporalCoordinator();
        var a = c.CreateContext(); var contract = Contract();
        c.GrantAggregateCreation(a, Guid.NewGuid(), Binder, contract, 0, 1);
        var x = Create(c, Birth(contract));
        int before = c.Events.Count;
        Assert.Throws<InvalidDataException>(() => Round(c, _ => Read(x, First)));
        Assert.Equal(before, c.Events.Count);
    }

    [Fact]
    public void ConfidentialInitialValueCannotEnterPublicAggregateProposal()
    {
        var contract = Contract();
        Assert.Throws<InvalidDataException>(() => new PortableAggregateCreationRequest(Binder, contract,
            [new(PrimitiveType.Int32, 1, PortableEventVisibility.Secret), new(PrimitiveType.Int32, 2)]));
    }
}
