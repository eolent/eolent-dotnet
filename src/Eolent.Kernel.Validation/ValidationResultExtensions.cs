using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Eolent.Kernel.Errors;
using FluentValidation.Results;

namespace Eolent.Kernel.Validation;

/// <summary>
/// Turns the result of a FluentValidation validator into the <c>400 Eolent.Validation</c> error of spec/error-format.md section 4. Module
/// contracts expose plain request types and this error shape, never FluentValidation types (ADR 0005), so validators stay inside the application layer.
/// </summary>
public static partial class ValidationResultExtensions
{
    [GeneratedRegex(@"^(.*?)\[(\d+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex Indexer();

    // The code grammar of spec/error-format.md section 3: dotted PascalCase segments of ASCII letters and digits, at least two.
    [GeneratedRegex(@"^[A-Z][A-Za-z0-9]*(\.[A-Z][A-Za-z0-9]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    /// <summary>Throws <see cref="EolentValidationException"/> with one item per failure when <paramref name="result"/> is not valid.</summary>
    public static void ThrowIfInvalid(this ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.IsValid)
        {
            throw result.ToException();
        }
    }

    /// <summary>
    /// Adds the failures of <paramref name="result"/> to <paramref name="errors"/>, so that one answer names all of several validations. <paramref name="prefix"/> is the pointer of what was
    /// validated, such as <c>/lines/3</c> (<c>RecordLines.PointerOf(3)</c>).
    /// </summary>
    public static void AddTo(this ValidationResult result, ICollection<ValidationItem> errors, string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(errors);
        foreach (var failure in result.Errors)
        {
            var item = ToItem(failure);
            var pointer = prefix.Length == 0 ? item.BodyPath : prefix + item.BodyPath;
            errors.Add(new ValidationItem(item.Code, pointer, item.Parameter, item.Arguments));
        }
    }

    /// <summary>The validation error for the failures of an invalid result.</summary>
    public static EolentValidationException ToException(this ValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new EolentValidationException([.. result.Errors.Select(ToItem)]);
    }

    /// <summary>One failure as an item: the code of the rule, a JSON Pointer to the property, and the message arguments of the failure.</summary>
    public static ValidationItem ToItem(this ValidationFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var arguments = failure.FormattedMessagePlaceholderValues?
            .Where(static p => p.Key is not ("PropertyName" or "PropertyPath" or "PropertyValue" or "CollectionIndex" or "ComparisonProperty" or "ComparisonValue" or "RegularExpression"))
            .ToDictionary(static p => ToCamel(p.Key), static p => (object?)p.Value, StringComparer.Ordinal);
        return new ValidationItem(CodeOf(failure), ToPointer(failure.PropertyName), null, arguments);
    }

    /// <summary>
    /// The code of a failure: a code the validator set with <c>WithErrorCode</c> that follows the code grammar (a module code such as
    /// <c>Identity.Users.PasswordTooWeak</c>, or an <c>Eolent.Validation.*</c> item code) is kept; FluentValidation's own rule codes are mapped
    /// to the platform item codes. Arguments are the message placeholders of the failure without the property internals and without the value compared with
    /// (<c>ComparisonValue</c> can be another field, such as a password); a validator that adds its own placeholders is responsible for what they carry.
    /// </summary>
    public static string CodeOf(ValidationFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        var code = failure.ErrorCode;
        if (!string.IsNullOrEmpty(code) && CodePattern().IsMatch(code))
        {
            return code;
        }

        return code switch
        {
            "NotNullValidator" or "NotEmptyValidator" => "Eolent.Validation.Required",
            "MaximumLengthValidator" => "Eolent.Validation.TooLong",
            "MinimumLengthValidator" => "Eolent.Validation.TooShort",
            "LengthValidator" => IsTooShort(failure) ? "Eolent.Validation.TooShort" : "Eolent.Validation.TooLong",
            "InclusiveBetweenValidator" or "ExclusiveBetweenValidator" or "GreaterThanValidator" or "GreaterThanOrEqualValidator"
                or "LessThanValidator" or "LessThanOrEqualValidator" => "Eolent.Validation.OutOfRange",
            _ => "Eolent.Validation.Invalid",
        };
    }

    // A Length(min, max) rule is one validator for both cases; the placeholders tell which bound was broken.
    private static bool IsTooShort(ValidationFailure failure)
        => failure.FormattedMessagePlaceholderValues is { } values
            && values.TryGetValue("TotalLength", out var total) && total is int length
            && values.TryGetValue("MinLength", out var min) && min is int minimum
            && length < minimum;

    /// <summary>
    /// A FluentValidation property path as a JSON Pointer (RFC 6901) in the camelCase of the API representation:
    /// <c>Address.Street</c> becomes <c>/address/street</c> and <c>Lines[2].Quantity</c> becomes <c>/lines/2/quantity</c>. An empty path (a failure of the whole object) has no pointer.
    /// </summary>
    public static string? ToPointer(string? propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return null;
        }

        var pointer = new StringBuilder();
        foreach (var segment in propertyName.Split('.'))
        {
            var match = Indexer().Match(segment);
            var name = match.Success ? match.Groups[1].Value : segment;
            if (name.Length > 0)
            {
                pointer.Append('/').Append(Escape(ToCamel(name)));
            }

            if (match.Success)
            {
                pointer.Append('/').Append(match.Groups[2].Value);
            }
        }

        return pointer.Length == 0 ? null : pointer.ToString();
    }

    private static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string ToCamel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]) + name[1..];
}
