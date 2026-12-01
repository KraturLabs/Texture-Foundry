namespace FFXITextureLab.Core;

/// <summary>A model selection shared by recipe tools: one Primary, optionally one 50/50 partner.</summary>
public sealed record ModelRecipe
{
    public string Primary { get; }
    public string? BlendWith { get; }

    public ModelRecipe(string primary, string? blendWith = null)
    {
        if (string.IsNullOrWhiteSpace(primary))
            throw new ArgumentException("A recipe requires a Primary model.", nameof(primary));
        if (primary.Equals(blendWith, StringComparison.Ordinal))
            throw new ArgumentException("Primary and Blend with must use different models.", nameof(blendWith));
        Primary = primary;
        BlendWith = blendWith;
    }

    public string Label(IReadOnlyList<CustomModelInfo> library)
    {
        string Name(string id) => library.Single(m => m.Id == id && m.Compatible).DisplayName;
        return BlendWith is null ? Name(Primary) : $"{Name(Primary)} + {Name(BlendWith)}";
    }
}
