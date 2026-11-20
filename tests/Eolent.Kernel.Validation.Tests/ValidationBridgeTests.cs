using System.Collections.Generic;
using System.Linq;
using Eolent.Kernel.Errors;
using FluentValidation;

namespace Eolent.Kernel.Validation.Tests;

public sealed class ValidationBridgeTests
{
    private sealed class Address
    {
        public string Street { get; set; } = string.Empty;
    }

    private sealed class Line
    {
        public int Quantity { get; set; }
    }

    private sealed class CreateUser
    {
        public string? Email { get; set; }

        public string DisplayName { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;

        public int Age { get; set; }

        public Address Address { get; set; } = new();

        public List<Line> Lines { get; set; } = [];
    }

    private sealed class CreateUserValidator : AbstractValidator<CreateUser>
    {
        public CreateUserValidator()
        {
            RuleFor(x => x.Email).NotEmpty();
            RuleFor(x => x.DisplayName).MaximumLength(5);
            RuleFor(x => x.Password).MinimumLength(8).WithErrorCode("Identity.Users.PasswordTooWeak");
            RuleFor(x => x.Age).InclusiveBetween(18, 120);
            RuleFor(x => x.Address.Street).NotEmpty();
            RuleForEach(x => x.Lines).ChildRules(line => line.RuleFor(l => l.Quantity).GreaterThan(0));
            RuleFor(x => x.DisplayName).Must(_ => false).WithMessage("never").When(x => x.DisplayName == "never");
        }
    }

    private static EolentValidationException Fail(CreateUser request)
    {
        var result = new CreateUserValidator().Validate(request);
        return Assert.Throws<EolentValidationException>(result.ThrowIfInvalid);
    }

    [Fact]
    public void A_valid_request_does_not_throw()
    {
        var request = new CreateUser { Email = "a@b.c", DisplayName = "Jana", Password = "longenough", Age = 30, Address = new Address { Street = "Main" } };

        new CreateUserValidator().Validate(request).ThrowIfInvalid();
    }

    [Fact]
    public void Every_failure_becomes_an_item_with_the_platform_code_a_json_pointer_and_camel_case()
    {
        var exception = Fail(new CreateUser { Email = "", DisplayName = "far too long", Password = "short", Age = 5, Address = new Address(), Lines = [new Line { Quantity = 0 }, new Line { Quantity = 3 }, new Line { Quantity = -1 }] });

        var items = exception.Items.ToDictionary(static i => i.BodyPath!, static i => i.Code);

        Assert.Equal(400, exception.Status);
        Assert.Equal("Eolent.Validation", exception.Code);
        Assert.Equal("Eolent.Validation.Required", items["/email"]);
        Assert.Equal("Eolent.Validation.TooLong", items["/displayName"]);
        Assert.Equal("Identity.Users.PasswordTooWeak", items["/password"]);
        Assert.Equal("Eolent.Validation.OutOfRange", items["/age"]);
        Assert.Equal("Eolent.Validation.Required", items["/address/street"]);
        Assert.Equal("Eolent.Validation.OutOfRange", items["/lines/0/quantity"]);
        Assert.Equal("Eolent.Validation.OutOfRange", items["/lines/2/quantity"]);
        Assert.False(items.ContainsKey("/lines/1/quantity"));
    }

    [Fact]
    public void The_message_arguments_of_a_failure_become_named_arguments_without_the_property_internals()
    {
        var exception = Fail(new CreateUser { Email = "a@b.c", DisplayName = "far too long", Password = "longenough", Age = 30, Address = new Address { Street = "x" } });

        var item = Assert.Single(exception.Items);

        Assert.Equal(5, item.Arguments!["maxLength"]);
        Assert.Equal(12, item.Arguments["totalLength"]);
        Assert.DoesNotContain("propertyName", item.Arguments.Keys);
        Assert.DoesNotContain("propertyValue", item.Arguments.Keys);
    }

    private sealed class Signup
    {
        public string Password { get; set; } = string.Empty;

        public string Confirm { get; set; } = string.Empty;
    }

    [Fact]
    public void The_value_a_property_is_compared_with_is_never_echoed_to_the_client()
    {
        var validator = new InlineValidator<Signup>();
        validator.RuleFor(x => x.Confirm).Equal(x => x.Password);

        var exception = Assert.Throws<EolentValidationException>(() => validator.Validate(new Signup { Password = "hunter2-secret", Confirm = "other" }).ThrowIfInvalid());

        var item = Assert.Single(exception.Items);
        Assert.DoesNotContain("comparisonValue", item.Arguments!.Keys);
        Assert.DoesNotContain(item.Arguments.Values, v => (v as string)?.Contains("hunter2", System.StringComparison.Ordinal) == true);
    }

    [Theory]
    [InlineData("Identity.Users.PasswordTooWeak", "Identity.Users.PasswordTooWeak")]
    [InlineData("Eolent.Validation.Required", "Eolent.Validation.Required")]
    [InlineData("A.", "Eolent.Validation.Invalid")]
    [InlineData("Identity..Weak", "Eolent.Validation.Invalid")]
    [InlineData("Identity.users.weak", "Eolent.Validation.Invalid")]
    [InlineData("Identity.Users.Pass word", "Eolent.Validation.Invalid")]
    [InlineData("NoDot", "Eolent.Validation.Invalid")]
    public void A_custom_error_code_is_kept_only_when_it_follows_the_code_grammar(string code, string expected)
    {
        var failure = new FluentValidation.Results.ValidationFailure("Email", "bad") { ErrorCode = code };

        Assert.Equal(expected, ValidationResultExtensions.CodeOf(failure));
    }

    [Theory]
    [InlineData("Email", "/email")]
    [InlineData("Address.Street", "/address/street")]
    [InlineData("Lines[2].Quantity", "/lines/2/quantity")]
    [InlineData("Tags[0]", "/tags/0")]
    [InlineData("A/B", "/a~1B")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Property_paths_are_json_pointers(string? path, string? expected)
    {
        Assert.Equal(expected, ValidationResultExtensions.ToPointer(path));
    }
}
