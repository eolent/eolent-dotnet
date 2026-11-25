using System;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Errors;
using Eolent.Kernel.Persistence;
using Eolent.Parties.Application;

namespace Eolent.Parties.Tests;

/// <summary>The serialisable wrapper of the module (PRD X3, X4): a raced unique index repeats the use case and is mapped only when it keeps happening.</summary>
public sealed class TransactionTests
{
    private sealed class Unit(int failures, string constraint) : IUnitOfWork
    {
        public int Runs { get; private set; }

        public Task CommitAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<T> ExecuteSerializableAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
        {
            Runs++;
            return Runs <= failures ? throw new UniqueViolationException("duplicate") { ConstraintName = constraint } : work(cancellationToken);
        }
    }

    [Fact]
    [Trait("requirement", "X4")]
    public async Task A_unique_violation_repeats_the_use_case_and_the_second_run_answers()
    {
        var unit = new Unit(1, "IX_parties_company_TenantId_Country_RegistrationNumber");

        var result = await PartiesTransactions.RunAsync(unit, _ => Task.FromResult(42), CancellationToken.None);

        Assert.Equal((42, 2), (result, unit.Runs));
    }

    [Theory]
    [Trait("requirement", "X4")]
    [InlineData("IX_parties_company_TenantId_Country_RegistrationNumber", "Parties.Company.RegistrationNumberRaced")]
    [InlineData("IX_parties_company_TenantId_Country_TaxNumber", "Parties.Company.TaxNumberRaced")]
    [InlineData("IX_parties_person_TenantId_Email", "Parties.Person.EmailRaced")]
    [InlineData("IX_parties_relationship_name_TenantId_Code", "Parties.RelationshipName.CodeRaced")]
    [InlineData("IX_something_else", "Parties.Request.Conflict")]
    [InlineData(null, "Parties.Request.Conflict")]
    public async Task A_violation_that_keeps_happening_is_the_validation_error_of_its_rule(string? constraint, string code)
    {
        var unit = new Unit(int.MaxValue, constraint!);

        var error = await Assert.ThrowsAsync<EolentValidationException>(() => PartiesTransactions.RunAsync(unit, _ => Task.FromResult(1), CancellationToken.None));

        Assert.Equal(code, Assert.Single(error.Items).Code);
        Assert.Equal(3, unit.Runs);
    }
}
