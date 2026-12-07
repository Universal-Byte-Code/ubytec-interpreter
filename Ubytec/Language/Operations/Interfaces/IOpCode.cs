namespace Ubytec.Language.Operations.Interfaces
{
    /// <summary>Instruction exposing its core opcode byte and compilation contract.</summary>
    public interface IOpCode : IUbytecEntity
    {
        /// <summary>Opcode byte exposed by the instruction.</summary>
        byte OpCode { get; }
    }

}
