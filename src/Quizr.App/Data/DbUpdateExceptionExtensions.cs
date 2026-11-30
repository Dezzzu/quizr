using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Quizr.App.Data;

// The insert that loses a race on a unique index. Where a caller catches this, the index is
// the mechanism — a duplicate notification, a franchise name already taken, a tap already
// armed — so losing the race is an answer rather than a fault.
internal static class DbUpdateExceptionExtensions
{
    extension(DbUpdateException ex)
    {
        public bool IsUniqueViolation =>
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
    }
}
