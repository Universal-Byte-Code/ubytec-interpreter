using System.Text.Json;
using Ubytec.Language.Operations;

namespace Ubytec.Language.Portable;

/// <summary>Complete single-context observation. A fault terminates the supervised process.</summary>
public sealed record PortableNativeTraceResult(IReadOnlyList<PortablePublishedEvent> Events, int? ExitCode);

/// <summary>
/// Reference offline consumer of the trusted Linux observer's JSONL stream. Validates
/// the complete stream before exposing a ledger. No inference of activation from PC alone.
/// Not a production loader, authentication boundary or parallel scheduler.
/// </summary>
public static class PortableNativeActivationTrace
{
    private sealed record Frame(PortableLifecycleEvent Entry, ulong Rsp)
    {
        internal List<int> Regions { get; } = [];
        internal List<PortableScopeInstanceId> Scopes { get; } = [];
    }

    public static PortableNativeTraceResult Consume(ReadOnlySpan<byte> ubcm, PortableExecutionProfile profile,
        PortableElfProvenance map, ReadOnlySpan<byte> elf, string observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        if (observations.Length > 2_000_000 || map.ActivationMarkers.Count == 0)
            throw new InvalidDataException("Missing markers or oversized observation stream.");
        var markers = map.ActivationMarkers.ToDictionary(marker => marker.Offset);
        var scopeMarkers = map.ScopeMarkers.ToDictionary(marker => marker.Offset);
        var identity = new PortableRuntimeIdentity();
        var instance = identity.Load(ubcm, profile);
        identity.BindNative(instance, map, elf);
        var context = identity.CreateContext();
        var publication = new PortableEventPublication(identity.Session);
        var stack = new Stack<Frame>();
        void Transition(Frame frame, IReadOnlyList<int> target, int? reenter = null)
        {
            foreach (var step in RuntimeScopePath.Plan(frame.Regions, target, reenter))
            {
                if (step.Change == RuntimeScopeChange.Leave)
                {
                    publication.Publish(identity.LeaveObservedScope(frame.Scopes[^1], step.Region));
                    frame.Scopes.RemoveAt(frame.Scopes.Count - 1);
                    frame.Regions.RemoveAt(frame.Regions.Count - 1);
                }
                else
                {
                    var entry = identity.EnterObservedScope(frame.Entry.Activation, step.Region);
                    publication.Publish(entry);
                    frame.Scopes.Add(entry.Scope);
                    frame.Regions.Add(step.Region);
                }
            }
        }
        bool terminal = false;
        int? exit = null;
        using var reader = new StringReader(observations);
        int count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (++count > 4097 || terminal || line.Length == 0)
                throw new InvalidDataException("Invalid observation stream length or terminal ordering.");
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            switch (row.GetProperty("kind").GetString())
            {
                case "activation":
                    ulong offset = row.GetProperty("image_offset").GetUInt64();
                    ulong rsp = row.GetProperty("rsp").GetUInt64();
                    if (scopeMarkers.TryGetValue(offset, out var scopeMarker))
                    {
                        if (!stack.TryPeek(out var current) || current.Entry.FunctionIndex != scopeMarker.FunctionIndex ||
                            rsp >= current.Rsp)
                            throw new InvalidDataException("Scope marker conflicts with active invocation.");
                        Transition(current, scopeMarker.Regions, scopeMarker.Reenter);
                        break;
                    }
                    if (!markers.TryGetValue(offset, out var marker))
                        throw new InvalidDataException("Observed breakpoint has no verified lifecycle marker.");
                    if (marker.Enter)
                    {
                        if (stack.TryPeek(out var parent) && rsp >= parent.Rsp)
                            throw new InvalidDataException("Nested invocation did not descend the native stack.");
                        var entry = identity.EnterObserved(context, instance, marker.FunctionIndex);
                        publication.Publish(entry);
                        var frame = new Frame(entry, rsp);
                        stack.Push(frame);
                        Transition(frame, new[] { -1 });
                    }
                    else
                    {
                        if (!stack.TryPeek(out var frame) || frame.Entry.FunctionIndex != marker.FunctionIndex ||
                            frame.Rsp != rsp)
                            throw new InvalidDataException("Native return conflicts with active invocation.");
                        Transition(frame, Array.Empty<int>());
                        publication.Publish(identity.CloseObserved(frame.Entry.Activation));
                        stack.Pop();
                    }
                    break;
                case "fault":
                    if (!stack.TryPeek(out var active))
                        throw new InvalidDataException("Fault outside a known activation; context-only fault model pending.");
                    var pc = row.GetProperty("image_offset");
                    int signal = row.GetProperty("signal").GetInt32(), code = row.GetProperty("code").GetInt32();
                    if (signal is not (4 or 7 or 8 or 11) || code <= 0)
                        throw new InvalidDataException("Not a supported synchronous fault observation.");
                    var fault = identity.RecordNativeFault(active.Entry.Activation,
                        pc.ValueKind == JsonValueKind.Null ? null : pc.GetUInt64(), signal, code);
                    publication.Publish(fault);
                    while (stack.TryPop(out var abandoned))
                    {
                        Transition(abandoned, Array.Empty<int>());
                        publication.Publish(identity.CloseObserved(abandoned.Entry.Activation, aborted: true));
                    }
                    terminal = true;
                    break;
                case "exit":
                    exit = row.GetProperty("code").GetInt32();
                    if (stack.Count != 0 || exit is < 0 or > 255)
                        throw new InvalidDataException("Process exited with unresolved activations or invalid status.");
                    terminal = true;
                    break;
                default:
                    throw new InvalidDataException("Unknown observation kind.");
            }
        }
        if (!terminal) throw new InvalidDataException("Observation stream has no terminal event.");
        identity.RetireContext(context);
        identity.Unload(instance);
        return new PortableNativeTraceResult(publication.Events, exit);
    }
}
