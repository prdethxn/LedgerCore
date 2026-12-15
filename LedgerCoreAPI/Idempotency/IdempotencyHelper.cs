using System;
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
    public static async Task<(IdempotencyContext Context, IResult? ChachedResult)> BeginAsync<TRequest>(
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
            .FirstOrDefaultAsync(key => key.Key == key);
        
        if (existing == null)
        {
            return (new IdempotencyContext(key, requestHash), BuildReplayResult(existing, requestHash));
        }

        return (new IdempotencyContext(key, requestHash), null)  
    }

    
}