using System;
using System.IO.Pipelines;
using System.Net.Cache;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using LedgerCoreAPI.Data;
using LedgerCoreAPI.Exceptions;
using LedgerCoreAPI.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
namespace LedgerCoreAPI.Idempotency;

public record IdempotencyContext(string Key, string RequestHash);

public static class IdempotencyHelper
{
    //Validate required idempotency-key header, hashes the request payload,
    //and returns and already-committed response if this key was used earlier.
    public static async Task<(IdempotencyContext Context, IResult? CachedResult)> BeginAsync<TRequest>(
        HttpRequest httpRequest,
        TRequest payload,
        AppDbContext db
    )
    {
        if (!httpRequest.Headers.TryGetValue("Idempotency-Key", out var headerValues) ||
            string.IsNullOrWhiteSpace(headerValues.FirstOrDefault()))
        {
            throw new InvalidInputException("Header 'Idempotency-Key' is required for write operations.");
        }

        var key = headerValues.First()!.Trim();
        var requestHash = ComputeSha256(JsonSerializer.Serialize(payload));

        var existing = await db.IdempotencyKeys
            .AsNoTracking()
            .FirstOrDefaultAsync(k => k.Key == key);
        
        if (existing != null)
        {
            return (new IdempotencyContext(key, requestHash), BuildReplayResult(existing, requestHash));
        }

        return (new IdempotencyContext(key, requestHash), null);
    }

    //Inserts the idempotency key row inside the same db transaction as stock_levels and movmenets,
    //commits, and handles concurrent duplicate PK races by retruning the winner's response.
    public static async Task<IResult> CommitWithIdempotencyAsync(
        AppDbContext db,
        IDbContextTransaction transaction,
        IdempotencyContext idempotency,
        object responsePayload,
        int statusCode = StatusCodes.Status200OK)
    {
        var responseJson = JsonSerializer.Serialize(responsePayload);

        db.IdempotencyKeys.Add(new IdempotencyKey
        {
            Key = idempotency.Key,
            RequestHash = idempotency.RequestHash,
            ResponseStatus = statusCode,
            ResponseBody = responseJson
        });

        try
        {
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Results.Text(responseJson, "application/json", statusCode: statusCode);
        }
        catch (DbUpdateException ex) when (IsUniqueKeyViolation(ex))
        {
            //Another identical request beat the current one and committed first.
            //Roll back duplicate stock/movement changes and return the winner's response
            await transaction.RollbackAsync();
            db.ChangeTracker.Clear();

            var winner = await db.IdempotencyKeys
                .AsNoTracking()
                .FirstOrDefaultAsync(k => k.Key == idempotency.Key);
            
            if (winner == null)
            {
                throw;
            }

            return BuildReplayResult(winner, idempotency.RequestHash);
        }
    }

        private static IResult BuildReplayResult(IdempotencyKey stored, string currentHash)
        {
            if (!string.Equals(stored.RequestHash, currentHash, StringComparison.Ordinal))
           {
            throw new InvalidInputException($"Idempotency-Key '{stored.Key}' was already used with a different request body.");
           }
           return Results.Text(stored.ResponseBody, "application/json", statusCode: stored.ResponseStatus);
         }

        private static string ComputeSha256(string input)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
            return Convert.ToHexString(bytes);
        }

        private static bool IsUniqueKeyViolation(DbUpdateException ex) =>
            ex.InnerException is PostgresException pgEx && pgEx.SqlState == PostgresErrorCodes.UniqueViolation;

}
    


