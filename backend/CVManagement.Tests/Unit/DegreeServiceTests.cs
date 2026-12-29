using CVManagement.Abstractions;
using CVManagement.DTOs;
using CVManagement.Entities;
using CVManagement.Results;
using CVManagement.Services;
using NSubstitute;
using Xunit;

namespace CVManagement.Tests.Unit;

public sealed class DegreeServiceTests
{
    private readonly IDegreeRepository _degrees = Substitute.For<IDegreeRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();

    private readonly ICurrentTenant _tenant = Substitute.For<ICurrentTenant>();

    public DegreeServiceTests() => _tenant.Id.Returns(CallerTenant);

    private DegreeService CreateSut() => new(_degrees, _unitOfWork, _tenant);

    // Every repository call below is set up for this tenant only: a call that names another one, or
    // none, gets the substitute's empty answer.
    private const int CallerTenant = 7;

    [Fact]
    public async Task CreateAsync_DuplicateName_ReturnsValidationFailure()
    {
        _degrees.NameTakenAsync("BSc", CallerTenant, Arg.Is<int?>(x => x == null), Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateSut().CreateAsync(new DegreeRequest { Name = "BSc" });

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Validation, result.Failure.Kind);
        _degrees.DidNotReceive().Add(Arg.Any<Degree>());
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync();
    }

    [Fact]
    public async Task CreateAsync_FreshName_SavesAndReturnsPersistedDto()
    {
        var stored = new DegreeDto { Id = 10, Name = "MSc" };
        _degrees.GetAsync(Arg.Any<int>(), CallerTenant).Returns(stored);

        var result = await CreateSut().CreateAsync(new DegreeRequest { Name = "MSc" });

        Assert.True(result.IsSuccess);
        Assert.Same(stored, result.Value);
        _degrees.Received(1).Add(Arg.Is<Degree>(d => d.Name == "MSc" && d.TenantId == CallerTenant));
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateAsync_NameTakenByAnotherDegree_ReturnsValidationFailure()
    {
        _degrees.FindAsync(1, CallerTenant).Returns(new Degree { Id = 1, Name = "BSc" });
        _degrees.NameTakenAsync("MSc", CallerTenant, Arg.Is<int?>(x => x == 1), Arg.Any<CancellationToken>()).Returns(true);

        var result = await CreateSut().UpdateAsync(1, new DegreeRequest { Name = "MSc" });

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Validation, result.Failure.Kind);
        await _unitOfWork.DidNotReceiveWithAnyArgs().SaveChangesAsync();
    }

    [Fact]
    public async Task UpdateAsync_HappyPath_RenamesAndSaves()
    {
        var degree = new Degree { Id = 1, Name = "BSc" };
        _degrees.FindAsync(1, CallerTenant).Returns(degree);
        _degrees.NameTakenAsync("MSc", CallerTenant, Arg.Is<int?>(x => x == 1), Arg.Any<CancellationToken>()).Returns(false);

        var result = await CreateSut().UpdateAsync(1, new DegreeRequest { Name = "MSc" });

        Assert.True(result.IsSuccess);
        Assert.Equal("MSc", degree.Name);
        await _unitOfWork.Received(1).SaveChangesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteAsync_DegreeAssignedToCandidates_IsBlocked()
    {
        _degrees.ExistsAsync(1, CallerTenant).Returns(true);
        _degrees.IsAssignedToCandidatesAsync(1, CallerTenant).Returns(true);

        var result = await CreateSut().DeleteAsync(1);

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Validation, result.Failure.Kind);
        await _degrees.DidNotReceiveWithAnyArgs().RemoveAsync(default, default);
    }

    [Fact]
    public async Task DeleteAsync_MissingDegree_NeverReachesTheDelete()
    {
        var result = await CreateSut().DeleteAsync(1);

        Assert.Equal(FailureKind.NotFound, result.Failure.Kind);
        await _degrees.DidNotReceiveWithAnyArgs().RemoveAsync(default, default);
    }

    /// The degree was unused when it was checked; what the delete itself finds is the answer.
    [Theory]
    [InlineData(DegreeRemoval.Removed, null)]
    [InlineData(DegreeRemoval.InUse, FailureKind.Validation)]
    [InlineData(DegreeRemoval.NotFound, FailureKind.NotFound)]
    public async Task DeleteAsync_UnusedDegree_AnswersWhatTheDeleteFound(DegreeRemoval outcome, FailureKind? failure)
    {
        _degrees.ExistsAsync(1, CallerTenant).Returns(true);
        _degrees.RemoveAsync(1, CallerTenant).Returns(outcome);

        var result = await CreateSut().DeleteAsync(1);

        Assert.Equal(failure is null, result.IsSuccess);
        Assert.Equal(failure, result.IsSuccess ? null : result.Failure.Kind);
    }

    [Fact]
    public async Task CleanupUnassignedAsync_NothingToRemove_ReportsZero()
    {
        _degrees.RemoveUnassignedAsync(CallerTenant, Arg.Any<CancellationToken>()).Returns(new List<Degree>());

        var result = await CreateSut().CleanupUnassignedAsync();

        Assert.Equal(0, result.DeletedCount);
        Assert.Equal("No unused degrees found", result.Message);
    }

    [Fact]
    public async Task CleanupUnassignedAsync_ReportsWhatWasRemoved()
    {
        var removed = new List<Degree>
        {
            new() { Id = 2, Name = "MSc" },
            new() { Id = 3, Name = "PhD" }
        };
        _degrees.RemoveUnassignedAsync(CallerTenant, Arg.Any<CancellationToken>()).Returns(removed);

        var result = await CreateSut().CleanupUnassignedAsync();

        Assert.Equal(2, result.DeletedCount);
        Assert.Equal(new[] { 2, 3 }, result.DeletedDegrees.Select(d => d.Id));
    }

    [Fact]
    public async Task GetAllAsync_PassesPagingThroughAndReportsTotal()
    {
        var items = new List<DegreeDto> { new() { Id = 1, Name = "BSc" } };
        _degrees.GetAllAsync(CallerTenant, 2, 5, Arg.Any<CancellationToken>()).Returns(items);
        _degrees.CountAsync(CallerTenant, Arg.Any<CancellationToken>()).Returns(12);

        var result = await CreateSut().GetAllAsync(2, 5);

        Assert.Same(items, result.Items);
        Assert.Equal(12, result.TotalCount);
    }

    [Fact]
    public async Task CreateAsync_UniqueConstraintRaceAtSave_ReturnsValidationFailure()
    {
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new UniqueConstraintViolationException("dup", new Exception())));

        var result = await CreateSut().CreateAsync(new DegreeRequest { Name = "BSc" });

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Validation, result.Failure.Kind);
    }

    [Fact]
    public async Task UpdateAsync_UniqueConstraintRaceAtSave_ReturnsValidationFailure()
    {
        _degrees.FindAsync(1, CallerTenant).Returns(new Degree { Id = 1, Name = "BSc" });
        _unitOfWork.SaveChangesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<int>(new UniqueConstraintViolationException("dup", new Exception())));

        var result = await CreateSut().UpdateAsync(1, new DegreeRequest { Name = "MSc" });

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.Validation, result.Failure.Kind);
    }

    [Fact]
    public async Task GetAsync_MissingDegree_ReturnsNotFound()
    {
        _degrees.GetAsync(5, CallerTenant).Returns((DegreeDto?)null);

        var result = await CreateSut().GetAsync(5);

        Assert.False(result.IsSuccess);
        Assert.Equal(FailureKind.NotFound, result.Failure.Kind);
    }
}
