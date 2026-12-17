using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Eolent.Kernel.Outgoing;

namespace Eolent.Kernel.Tests.Outgoing;

/// <summary>
/// The failure kinds of an outgoing call are in the core kernel (hub plan collection-actions-and-failure-kinds, decisions 4 and 5): this project references only
/// <c>Eolent.Kernel</c>, as an Application layer does, and its use case below catches the exception and switches on the kind.
/// </summary>
public sealed class OutgoingCallExceptionTests
{
    /// <summary>The port to the outside service, as the Application layer declares it; Infrastructure implements it with a kernel client.</summary>
    private interface ISupplier
    {
        Task ConfirmAsync(string reference, CancellationToken cancellationToken);
    }

    /// <summary>A client that fails as a kernel client would: it lets the kernel's exception through.</summary>
    private sealed class Failing(OutgoingCallException failure) : ISupplier
    {
        public Task ConfirmAsync(string reference, CancellationToken cancellationToken) => Task.FromException(failure);
    }

    /// <summary>A use case of the Application layer: it decides on the kind.</summary>
    private static async Task<string> ConfirmBookingAsync(ISupplier supplier, string reference)
    {
        try
        {
            await supplier.ConfirmAsync(reference, CancellationToken.None);
            return "confirmed";
        }
        catch (OutgoingCallException failure)
        {
            return failure.Kind switch
            {
                OutgoingCallFailureKind.NoAnswer => "unknown, check with the supplier",
                OutgoingCallFailureKind.Refused => $"refused {(int?)failure.StatusCode}",
                OutgoingCallFailureKind.CircuitOpen or OutgoingCallFailureKind.NotConfigured => "not sent",
                _ => throw new InvalidOperationException("A kind the use case does not know."),
            };
        }
    }

    [Theory]
    [InlineData(OutgoingCallFailureKind.NoAnswer, null, "unknown, check with the supplier")]
    [InlineData(OutgoingCallFailureKind.Refused, HttpStatusCode.Conflict, "refused 409")]
    [InlineData(OutgoingCallFailureKind.CircuitOpen, null, "not sent")]
    [InlineData(OutgoingCallFailureKind.NotConfigured, null, "not sent")]
    public async Task A_use_case_that_references_only_the_core_kernel_switches_on_the_kind(OutgoingCallFailureKind kind, HttpStatusCode? status, string outcome)
    {
        var failure = new OutgoingCallException(kind, "The call of the client \"Booking.Supplier\" failed.", null, "Booking.Supplier", status);

        Assert.Equal(outcome, await ConfirmBookingAsync(new Failing(failure), "B-1"));
    }

    [Fact]
    public void The_kinds_and_the_exception_are_in_the_core_kernel_and_this_project_does_not_reference_the_HTTP_package()
    {
        Assert.Equal("Eolent.Kernel", typeof(OutgoingCallException).Assembly.GetName().Name);
        Assert.Equal("Eolent.Kernel", typeof(OutgoingCallFailureKind).Assembly.GetName().Name);
        Assert.Equal("Eolent.Kernel.Outgoing", typeof(OutgoingCallException).Namespace);
        Assert.DoesNotContain(typeof(OutgoingCallExceptionTests).Assembly.GetReferencedAssemblies(), static a => a.Name == "Eolent.Kernel.Http");
        Assert.DoesNotContain(typeof(OutgoingCallException).Assembly.GetReferencedAssemblies(), static a => a.Name == "Eolent.Kernel.Http");
    }

    [Fact]
    public void The_exception_keeps_its_members_and_is_an_HttpRequestException()
    {
        var cause = new HttpRequestException(HttpRequestError.ConnectionError, "lost");
        var failure = new OutgoingCallException(OutgoingCallFailureKind.Refused, "refused", cause, "Booking.Supplier", HttpStatusCode.BadRequest, "{}");

        Assert.IsAssignableFrom<HttpRequestException>(failure);
        Assert.Equal((OutgoingCallFailureKind.Refused, "Booking.Supplier", HttpStatusCode.BadRequest, "{}"), (failure.Kind, failure.Client, failure.StatusCode, failure.ResponseBody));
        Assert.Equal(HttpRequestError.ConnectionError, failure.HttpRequestError);
        Assert.Same(cause, failure.InnerException);
        Assert.Equal(OutgoingCallFailureKind.NoAnswer, new OutgoingCallException().Kind);
        Assert.Equal(string.Empty, new OutgoingCallException("no answer").Client);
        Assert.Equal("NotConfigured,CircuitOpen,NoAnswer,Refused", string.Join(',', Enum.GetNames<OutgoingCallFailureKind>()));
    }
}
