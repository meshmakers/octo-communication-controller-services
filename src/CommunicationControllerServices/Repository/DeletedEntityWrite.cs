using Meshmakers.Octo.Runtime.Contracts.MongoDb;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;

/// <summary>
///     A state write of a loop over several entities, one of which may have been deleted since the loop's input was
///     read (a cached adapter configuration, an operator report). Such a write has nothing left to record, so the loop
///     skips the entity and goes on with the others. The engine answers a write to an erased entity with
///     <see cref="EntityNotFoundException" />; an engine that refuses updates of archived entities answers those the
///     same way. Every other failure surfaces unchanged.
/// </summary>
internal static class DeletedEntityWrite
{
    /// <summary>
    ///     Runs <paramref name="write" />, which must write exactly one entity. Returns false, after
    ///     <paramref name="onSkipped" />, when that entity is deleted.
    /// </summary>
    internal static async Task<bool> TrySkipDeletedAsync(Func<Task> write, Action onSkipped)
    {
        try
        {
            await write();
            return true;
        }
        catch (Exception e) when (IsEntityDeleted(e))
        {
            onSkipped();
            return false;
        }
    }

    /// <summary>True when the exception or one of its causes says that the written entity does not exist.</summary>
    internal static bool IsEntityDeleted(Exception? exception)
    {
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is EntityNotFoundException)
            {
                return true;
            }
        }

        return false;
    }
}
