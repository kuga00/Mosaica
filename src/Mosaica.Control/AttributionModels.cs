using System.Collections.ObjectModel;

namespace Mosaica.Control;

internal enum AttributionDeclarationKind
{
    Declared,
    NotRequired,
    Unknown,
}

internal enum AttributionResourceKind
{
    Data,
    Style,
    Glyphs,
    Sprite,
}

internal enum AttributionResourceOriginKind
{
    Uri,
    File,
    Archive,
    Caller,
    Generated,
}

internal enum AttributionInputKind
{
    ContainerMetadata,
    StyleMetadata,
    AssetMetadata,
    Caller,
}

/// <summary>Purpose of a link displayed with a map credit.</summary>
public enum AttributionLinkKind
{
    /// <summary>Original source of the data.</summary>
    Origin,
    /// <summary>License governing the data.</summary>
    License,
    /// <summary>Terms of use.</summary>
    Terms,
    /// <summary>Information about the provider.</summary>
    Provider,
}

internal enum AttributionPolicy
{
    RequireResolved,
    AllowUnknown,
}

internal enum AttributionComplianceState
{
    Resolved,
    HasUnknown,
    Invalid,
}

internal enum AttributionIssueKind
{
    Missing,
    Unknown,
    Invalid,
    Conflict,
    Extra,
    BindingMismatch,
}

internal sealed class AttributionResourceKey : IEquatable<AttributionResourceKey>
{
    internal AttributionResourceKey(
        AttributionResourceKind kind,
        string resourceId,
        string contentIdentity,
        AttributionResourceOriginKind originKind,
        Guid bindingId)
    {
        Kind = AttributionValidation.Enum(kind, nameof(kind));
        ResourceId = AttributionValidation.Text(resourceId, nameof(resourceId));
        ContentIdentity = AttributionValidation.Text(contentIdentity, nameof(contentIdentity));
        OriginKind = AttributionValidation.Enum(originKind, nameof(originKind));
        BindingId = bindingId != Guid.Empty
            ? bindingId
            : throw new ArgumentException("Binding id must not be empty.", nameof(bindingId));
    }

    public AttributionResourceKind Kind { get; }
    public string ResourceId { get; }
    public string ContentIdentity { get; }
    public AttributionResourceOriginKind OriginKind { get; }
    public Guid BindingId { get; }

    public bool Equals(AttributionResourceKey? other) => other is not null
        && Kind == other.Kind
        && string.Equals(ResourceId, other.ResourceId, StringComparison.Ordinal)
        && string.Equals(ContentIdentity, other.ContentIdentity, StringComparison.Ordinal)
        && OriginKind == other.OriginKind
        && BindingId == other.BindingId;

    public override bool Equals(object? obj) => Equals(obj as AttributionResourceKey);

    public override int GetHashCode() => HashCode.Combine(
        Kind,
        StringComparer.Ordinal.GetHashCode(ResourceId),
        StringComparer.Ordinal.GetHashCode(ContentIdentity),
        OriginKind,
        BindingId);
}

internal sealed class AttributionRequirement
{
    public AttributionRequirement(AttributionResourceKey key, bool required)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        Required = required;
    }

    public AttributionResourceKey Key { get; }
    public bool Required { get; }
}

/// <summary>A labelled HTTPS link associated with a credit.</summary>
public sealed class AttributionLink : IEquatable<AttributionLink>
{
    /// <summary>Creates a link with a display label and an absolute HTTPS address.</summary>
    /// <param name="kind">What the link points to, such as the license or the terms.</param>
    /// <param name="label">The text shown for the link.</param>
    /// <param name="uri">An absolute HTTPS address.</param>
    public AttributionLink(AttributionLinkKind kind, string label, Uri uri)
    {
        Kind = AttributionValidation.Enum(kind, nameof(kind));
        Label = AttributionValidation.Text(label, nameof(label));
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Attribution links must use an absolute HTTPS URI.", nameof(uri));
        Uri = uri;
    }

    /// <summary>Purpose of the link.</summary>
    public AttributionLinkKind Kind { get; }
    /// <summary>Text to display for this link.</summary>
    public string Label { get; }
    /// <summary>Absolute HTTPS destination.</summary>
    public Uri Uri { get; }

    /// <summary>Compares the kind, label and original URI string.</summary>
    public bool Equals(AttributionLink? other) => other is not null
        && Kind == other.Kind
        && string.Equals(Label, other.Label, StringComparison.Ordinal)
        && string.Equals(Uri.OriginalString, other.Uri.OriginalString, StringComparison.Ordinal);

    /// <summary>Whether the object is a link with the same values.</summary>
    public override bool Equals(object? obj) => Equals(obj as AttributionLink);

    /// <summary>Returns a hash of the kind, label and original URI string.</summary>
    public override int GetHashCode() => HashCode.Combine(
        Kind,
        StringComparer.Ordinal.GetHashCode(Label),
        StringComparer.Ordinal.GetHashCode(Uri.OriginalString));
}

/// <summary>Credit for a provider, with links in display order.</summary>
public sealed class AttributionEntry : IEquatable<AttributionEntry>
{
    /// <summary>Creates a provider credit and copies its list of links.</summary>
    /// <param name="providerId">An ID for the provider of the data, style or resource.</param>
    /// <param name="displayText">The credit text to show.</param>
    /// <param name="links">The links shown with the credit. The list is copied.</param>
    public AttributionEntry(string providerId, string displayText, IReadOnlyList<AttributionLink> links)
    {
        ProviderId = AttributionValidation.Text(providerId, nameof(providerId));
        DisplayText = AttributionValidation.Text(displayText, nameof(displayText));
        Links = AttributionValidation.Snapshot(links, nameof(links));
    }

    /// <summary>Identifier for the credited provider.</summary>
    public string ProviderId { get; }
    /// <summary>Credit text to show to the user.</summary>
    public string DisplayText { get; }
    /// <summary>Links associated with this credit.</summary>
    public IReadOnlyList<AttributionLink> Links { get; }

    /// <summary>Compares provider ID, display text and the ordered links.</summary>
    public bool Equals(AttributionEntry? other) => other is not null
        && string.Equals(ProviderId, other.ProviderId, StringComparison.Ordinal)
        && string.Equals(DisplayText, other.DisplayText, StringComparison.Ordinal)
        && Links.SequenceEqual(other.Links);

    /// <summary>Whether the object represents the same provider credit.</summary>
    public override bool Equals(object? obj) => Equals(obj as AttributionEntry);

    /// <summary>Returns a hash of the provider ID, text and ordered links.</summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ProviderId, StringComparer.Ordinal);
        hash.Add(DisplayText, StringComparer.Ordinal);
        foreach (var link in Links) hash.Add(link);
        return hash.ToHashCode();
    }
}

internal sealed class AttributionDeclaration
{
    private AttributionDeclaration(
        AttributionDeclarationKind kind,
        IReadOnlyList<AttributionEntry> entries,
        string? reason)
    {
        Kind = kind;
        Entries = entries;
        Reason = reason;
    }

    public AttributionDeclarationKind Kind { get; }
    public IReadOnlyList<AttributionEntry> Entries { get; }
    public string? Reason { get; }

    public static AttributionDeclaration Declared(IReadOnlyList<AttributionEntry> entries)
    {
        var snapshot = AttributionValidation.Snapshot(entries, nameof(entries));
        if (snapshot.Count == 0)
            throw new ArgumentException("A declared attribution must contain at least one entry.", nameof(entries));
        return new AttributionDeclaration(AttributionDeclarationKind.Declared, snapshot, null);
    }

    public static AttributionDeclaration NotRequired(string reason) => new(
        AttributionDeclarationKind.NotRequired,
        AttributionValidation.Empty<AttributionEntry>(),
        AttributionValidation.Text(reason, nameof(reason)));

    public static AttributionDeclaration Unknown(string reason) => new(
        AttributionDeclarationKind.Unknown,
        AttributionValidation.Empty<AttributionEntry>(),
        AttributionValidation.Text(reason, nameof(reason)));
}

internal sealed class AttributionDeclarationInput
{
    public AttributionDeclarationInput(
        AttributionInputKind inputKind,
        long inputSequence,
        AttributionDeclaration declaration)
    {
        InputKind = AttributionValidation.Enum(inputKind, nameof(inputKind));
        InputSequence = AttributionValidation.Sequence(inputSequence, nameof(inputSequence));
        Declaration = declaration ?? throw new ArgumentNullException(nameof(declaration));
    }

    public AttributionInputKind InputKind { get; }
    public long InputSequence { get; }
    public AttributionDeclaration Declaration { get; }
}

internal sealed class AttributionContribution
{
    internal AttributionContribution(
        AttributionResourceKey key,
        AttributionInputKind inputKind,
        long inputSequence,
        AttributionDeclaration declaration)
        : this(key, inputKind, inputSequence, declaration, null)
    {
    }

    internal AttributionContribution(
        AttributionResourceKey key,
        AttributionInputKind inputKind,
        long inputSequence,
        AttributionDeclaration declaration,
        string? invalidReason)
    {
        Key = key ?? throw new ArgumentNullException(nameof(key));
        InputKind = AttributionValidation.Enum(inputKind, nameof(inputKind));
        InputSequence = AttributionValidation.Sequence(inputSequence, nameof(inputSequence));
        Declaration = declaration ?? throw new ArgumentNullException(nameof(declaration));
        InvalidReason = invalidReason is null ? null : AttributionValidation.Text(invalidReason, nameof(invalidReason));
    }

    public AttributionResourceKey Key { get; }
    public AttributionInputKind InputKind { get; }
    public long InputSequence { get; }
    public AttributionDeclaration Declaration { get; }
    internal string? InvalidReason { get; }
}

internal sealed class AttributionIssue
{
    internal AttributionIssue(
        AttributionIssueKind kind,
        AttributionResourceKey key,
        string message,
        IReadOnlyList<AttributionInputKind> inputKinds)
    {
        Kind = AttributionValidation.Enum(kind, nameof(kind));
        Key = key ?? throw new ArgumentNullException(nameof(key));
        Message = AttributionValidation.Text(message, nameof(message));
        InputKinds = AttributionValidation.Snapshot(inputKinds, nameof(inputKinds));
    }

    public AttributionIssueKind Kind { get; }
    public AttributionResourceKey Key { get; }
    public string Message { get; }
    public IReadOnlyList<AttributionInputKind> InputKinds { get; }
}

internal sealed class AttributionResolution
{
    internal AttributionResolution(
        AttributionComplianceState complianceState,
        IReadOnlyList<AttributionEntry> entries,
        IReadOnlyList<AttributionIssue> issues,
        IReadOnlyList<AttributionResourceKey> coveredResources)
    {
        ComplianceState = AttributionValidation.Enum(complianceState, nameof(complianceState));
        Entries = AttributionValidation.Snapshot(entries, nameof(entries));
        Issues = AttributionValidation.Snapshot(issues, nameof(issues));
        CoveredResources = AttributionValidation.Snapshot(coveredResources, nameof(coveredResources));
    }

    public AttributionComplianceState ComplianceState { get; }
    public IReadOnlyList<AttributionEntry> Entries { get; }
    public IReadOnlyList<AttributionIssue> Issues { get; }
    public IReadOnlyList<AttributionResourceKey> CoveredResources { get; }
}

internal static class AttributionProfiles
{
    public static AttributionDeclarationInput OpenStreetMap(long inputSequence)
    {
        var copyright = new AttributionLink(
            AttributionLinkKind.Terms,
            "OpenStreetMap copyright and license",
            new Uri("https://www.openstreetmap.org/copyright", UriKind.Absolute));
        var odbl = new AttributionLink(
            AttributionLinkKind.License,
            "Open Data Commons Open Database License (ODbL)",
            new Uri("https://opendatacommons.org/licenses/odbl/", UriKind.Absolute));
        var entry = new AttributionEntry(
            "openstreetmap",
            "© OpenStreetMap contributors",
            new[] { copyright, odbl });
        return new AttributionDeclarationInput(
            AttributionInputKind.Caller,
            inputSequence,
            AttributionDeclaration.Declared(new[] { entry }));
    }
}

internal static class AttributionValidation
{
    internal static T Enum<T>(T value, string parameterName) where T : struct, Enum =>
        System.Enum.IsDefined(value)
            ? value
            : throw new ArgumentOutOfRangeException(parameterName, value, "Value is outside the closed enum.");

    internal static string Text(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("Value must be nonblank and have no leading or trailing whitespace.", parameterName);
        return value;
    }

    internal static long Sequence(long value, string parameterName) => value >= 0
        ? value
        : throw new ArgumentOutOfRangeException(parameterName, value, "Sequence must be non-negative.");

    internal static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(values, parameterName);
        var copy = values.ToArray();
        if (copy.Any(static value => value is null))
            throw new ArgumentException("Collection must not contain null values.", parameterName);
        return new ReadOnlyCollection<T>(copy);
    }

    internal static IReadOnlyList<T> Empty<T>() => Array.AsReadOnly(Array.Empty<T>());
}
