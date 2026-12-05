namespace AiReceptionist.SuperAdmin.Data;

/// <summary>The landing page's editable copy is one row; its table and starting content are part of
/// the shared schema (see <c>Shared/DatabaseSchema.cs</c>).</summary>
public static class LandingSchema
{
    /// <summary>The id of the one LandingContent row. The table's check constraint allows no other.</summary>
    public const int SingletonId = 1;
}
