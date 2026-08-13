namespace Mosaica.Style;

internal static class FeatureTokenParser
{
    internal static StyleValue<string> ParseStringTemplate(string template, string jsonPath)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(jsonPath);

        var segments = new List<FeatureTokenSegment>();
        var literalStart = 0;
        var tokenCount = 0;

        for (var index = 0; index < template.Length; index++)
        {
            switch (template[index])
            {
                case '}':
                    throw InvalidTemplate(jsonPath, "A closing brace must belong to a token.");

                case '{':
                    if (index > literalStart)
                    {
                        segments.Add(new FeatureTokenSegment(
                            IsToken: false,
                            template[literalStart..index]));
                    }

                    var close = template.IndexOf('}', index + 1);
                    if (close < 0)
                    {
                        throw InvalidTemplate(jsonPath, "A token is missing its closing brace.");
                    }

                    var propertyName = template[(index + 1)..close];
                    if (propertyName.Length == 0)
                    {
                        throw InvalidTemplate(jsonPath, "A token property name must not be empty.");
                    }

                    if (propertyName.IndexOf('{') >= 0)
                    {
                        throw InvalidTemplate(jsonPath, "Nested braces are not supported in a token.");
                    }

                    segments.Add(new FeatureTokenSegment(IsToken: true, propertyName));
                    tokenCount++;
                    index = close;
                    literalStart = close + 1;
                    break;
            }
        }

        if (literalStart < template.Length)
        {
            segments.Add(new FeatureTokenSegment(
                IsToken: false,
                template[literalStart..]));
        }

        return tokenCount == 0
            ? StyleValue<string>.Constant(template)
            : StyleValue<string>.FeatureToken(segments);
    }

    private static StyleCompileException InvalidTemplate(string jsonPath, string message) =>
        new(StyleErrorCode.InvalidValue, jsonPath, message);
}
