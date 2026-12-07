using Ubytec.Language.Syntax.TypeSystem;

namespace Ubytec.Language.HighLevel.Interfaces
{
    /// <summary>High-level declaration with a name and declaration modifiers.</summary>
    public interface IUbytecContextEntity : IUbytecHighLevelEntity
    {
        /// <summary>Declared entity name.</summary>
        public string Name { get; }
        /// <summary>Declared modifiers subject to validation.</summary>
        Types.TypeModifiers Modifiers { get; }
    }
}
