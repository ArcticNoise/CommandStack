namespace UniversalCommandStack.Tests;

public sealed class ContractTests
{
    [Fact]
    public void Public_exceptions_reject_invalid_arguments()
    {
        Assert.Throws<ArgumentNullException>(() => new CommandEventArgs(null!, CommandOperation.Execute));
        Assert.Throws<ArgumentException>(() => new CommandStackException(CommandStackExceptionKind.NothingToUndo, ""));
        Assert.Throws<ArgumentNullException>(() => new BatchCompensationException(null!, new Exception[] { new InvalidOperationException() }));
        Assert.Throws<ArgumentException>(() => new BatchCompensationException(new InvalidOperationException("op"), Array.Empty<Exception>()));

        var operation = new InvalidOperationException("op");
        var compensation = new InvalidOperationException("comp");
        var error = new BatchCompensationException(operation, new Exception[] { compensation });
        Assert.Same(operation, error.InnerException);
        Assert.Same(compensation, Assert.Single(error.CompensationExceptions));
    }

    [Fact]
    public void Busy_exception_is_an_invalid_operation()
    {
        var error = new CommandStackBusyException();
        Assert.IsAssignableFrom<InvalidOperationException>(error);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));
    }
}
