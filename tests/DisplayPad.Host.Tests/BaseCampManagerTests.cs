using DisplayPad.Host.Services;
using DisplayPad.Shared.Models;
using Xunit;

namespace DisplayPad.Host.Tests;

public sealed class BaseCampManagerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AlreadyExitedProcessesDoNotCauseAFalseFailure(bool cleanExit)
    {
        var result = BaseCampManager.DisableCore(
            _ => cleanExit ? OperationResult.Ok() : OperationResult.Fail(OperationErrorCode.AdminProcessExitCode, parameters: ["1"]),
            () => new BaseCampStatus(BaseCampState.Stopped, "Disabled", false));

        Assert.True(result.Success);
    }

    [Theory]
    [InlineData(BaseCampState.Stopped, "Disabled", true)]
    [InlineData(BaseCampState.Running, "Disabled", false)]
    [InlineData(BaseCampState.Stopped, "Automatic", false)]
    [InlineData(BaseCampState.NotInstalled, "", false)]
    public void SuccessfulCommandRequiresConfirmedServiceAndWorkerState(BaseCampState state, string mode, bool worker)
    {
        var result = BaseCampManager.DisableCore(_ => OperationResult.Ok(), () => new BaseCampStatus(state, mode, worker));
        Assert.Equal(OperationErrorCode.BaseCampDesiredStateNotReached, result.ErrorCode);
    }

    [Fact]
    public void RefusedElevationAndActualCommandFailureRemainVisible()
    {
        var denied = OperationResult.Fail(OperationErrorCode.AdminRightsDenied);
        Assert.Same(denied, BaseCampManager.DisableCore(_ => denied, () => throw new InvalidOperationException()));
        var failure = OperationResult.Fail(OperationErrorCode.AdminProcessExitCode, parameters: ["1"]);
        Assert.Same(failure, BaseCampManager.DisableCore(_ => failure,
            () => new BaseCampStatus(BaseCampState.Running, "Automatic", true)));
    }
}
