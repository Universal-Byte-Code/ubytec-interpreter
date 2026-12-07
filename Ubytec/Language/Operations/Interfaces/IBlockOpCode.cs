using Ubytec.Language.Syntax.Model;
using static Ubytec.Language.Syntax.TypeSystem.Types;

namespace Ubytec.Language.Operations.Interfaces
{
    /// <summary>Structured instruction exposing an optional block type and variable scope.</summary>
    public interface IBlockOpCode : IOpVariableScope
    {
        /// <summary>Optional declared block type.</summary>
        public UType? BlockType { get; init; }
    }
}
