namespace Ubytec.Language.HighLevel.Interfaces
{
    /// <summary>Common contract for a high-level declaration.</summary>
    public interface IUbytecHighLevelEntity : IUbytecEntity
    {
        /// <summary>Declaration identity.</summary>
        public Guid ID { get; }
        /// <summary>Validate the declaration and reject unsupported forms.</summary>
        public void Validate();
    }
}
