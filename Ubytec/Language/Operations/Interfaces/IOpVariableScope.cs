using Ubytec.Language.Syntax.Model;

namespace Ubytec.Language.Operations.Interfaces
{
    /// <summary>Instruction carrying a source variable declaration scope.</summary>
    public interface IOpVariableScope : IOpCode
    {
        /// <summary>Optional variable declaration expression.</summary>
        public SyntaxExpression? Variables { get; init; }
    }
}
