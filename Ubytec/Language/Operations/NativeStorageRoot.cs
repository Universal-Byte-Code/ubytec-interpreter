using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.Operations;

/// <summary>
/// Native lowering adapter for an already allocated inline region. AddressCode
/// pushes its base address and preserves preceding evaluation cells. The owner
/// of the region must keep it live, authorized and stable for the expression.
/// This does not allocate memory or publish an address in the portable ABI.
/// </summary>
internal sealed record NativeStorageRoot(StaticStorageLayout Layout, string AddressCode, bool ReadOnly = false);
