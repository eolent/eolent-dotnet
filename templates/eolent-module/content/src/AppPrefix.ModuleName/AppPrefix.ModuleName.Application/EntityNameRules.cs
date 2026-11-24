using FluentValidation;

namespace AppPrefix.ModuleName.Application;

/// <summary>What a client sends to create an entity.</summary>
/// <param name="Name">The name.</param>
public sealed record CreateEntityName(string Name);

/// <summary>What a client sends to change an entity: a JSON Merge Patch, so an absent property is left alone.</summary>
public sealed class UpdateEntityName
{
    /// <summary>The new name, or null to leave it alone.</summary>
    public string? Name { get; init; }
}

/// <summary>The rules of a new entity. They live here, in one place, and the bridge turns a failure into the validation error of the error format.</summary>
public sealed class CreateEntityNameValidator : AbstractValidator<CreateEntityName>
{
    /// <summary>The longest name.</summary>
    public const int NameLength = 100;

    /// <summary>Creates the validator.</summary>
    public CreateEntityNameValidator()
    {
        RuleFor(static e => e.Name).NotEmpty().MaximumLength(NameLength);
    }
}

/// <summary>The same rules for a change.</summary>
public sealed class UpdateEntityNameValidator : AbstractValidator<UpdateEntityName>
{
    /// <summary>Creates the validator.</summary>
    public UpdateEntityNameValidator()
    {
        When(static e => e.Name is not null, () => RuleFor(static e => e.Name!).NotEmpty().MaximumLength(CreateEntityNameValidator.NameLength));
    }
}
