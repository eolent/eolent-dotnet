using Eolent.Files.Contracts;
using Eolent.Files.Domain;

namespace Eolent.Files.Tests;

public sealed class ContractsTests
{
    [Fact]
    public void The_longest_owner_of_the_contract_is_the_column_of_the_table()
        => Assert.Equal(FileLimits.Owner, FileOwner.MaxLength);
}
