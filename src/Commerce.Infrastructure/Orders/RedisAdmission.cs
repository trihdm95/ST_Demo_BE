using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using StackExchange.Redis;

namespace Commerce.Infrastructure.Orders;

internal enum AdmissionOutcome { Admitted, Duplicate, Exhausted, Missing, Stale, Uncertain, Unavailable }

internal readonly record struct AdmissionDecision(AdmissionOutcome Outcome, Guid Generation = default);

public sealed class RedisAdmission(IConnectionMultiplexer connection)
{
    // A valid gate always has a positive TTL, an opaque generation and a nonnegative integer budget.
    private const string ReadGate = """
        local function gate()
            local kind = redis.call('TYPE', KEYS[1]).ok
            if kind == 'none' then return 'Missing', '', 0 end
            if kind ~= 'hash' then return 'Stale', '', 0 end
            local values = redis.call('HMGET', KEYS[1], 'generation', 'budget')
            local generation = values[1] or ''
            local budget = tonumber(values[2])
            if not string.match(generation, '^%x+$') or #generation ~= 32 or not budget or
                budget < 0 or budget > 2147483647 or budget ~= math.floor(budget) or
                redis.call('PTTL', KEYS[1]) < 1 then
                return 'Stale', generation, 0
            end
            return 'Ready', generation, budget
        end
        """;

    private const string Admit = ReadGate + """

        local state, generation, budget = gate()
        if state ~= 'Ready' then return {state, generation} end
        if redis.call('HEXISTS', KEYS[1], ARGV[2]) == 1 then return {'Duplicate', generation} end
        local quantity = tonumber(ARGV[1])
        if budget < quantity then return {'Exhausted', generation} end
        redis.call('HSET', KEYS[1], 'budget', budget - quantity, ARGV[2], '1')
        return {'Admitted', generation}
        """;

    private const string Inspect = ReadGate + """

        local state, generation = gate()
        return {state, generation}
        """;

    private const string Replace = ReadGate + """

        local state, generation = gate()
        if state ~= ARGV[1] or generation ~= ARGV[2] then return 0 end
        redis.call('DEL', KEYS[1])
        redis.call('HSET', KEYS[1], 'generation', ARGV[3], 'budget', ARGV[4])
        redis.call('PEXPIRE', KEYS[1], ARGV[5])
        return 1
        """;

    internal async Task<AdmissionDecision> AdmitAsync(Guid customerId, string key, Guid variantId, int quantity,
        CancellationToken cancellationToken)
    {
        var marker = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"{customerId:N}:{key}:{quantity}"))));
        var started = Stopwatch.GetTimestamp();
        AdmissionDecision decision;
        try
        {
            var response = await Execute(Admit, variantId, [quantity, $"op:{marker}"], cancellationToken);
            var fields = (RedisResult[])response!;
            var haveGeneration = Guid.TryParseExact((string?)fields[1], "N", out var generation);
            decision = new AdmissionDecision((string?)fields[0] switch
            {
                "Admitted" when haveGeneration => AdmissionOutcome.Admitted,
                "Duplicate" when haveGeneration => AdmissionOutcome.Duplicate,
                "Exhausted" when haveGeneration => AdmissionOutcome.Exhausted,
                "Missing" => AdmissionOutcome.Missing,
                _ => AdmissionOutcome.Stale
            }, generation);
        }
        catch (RedisTimeoutException)
        {
            decision = new AdmissionDecision(AdmissionOutcome.Uncertain);
        }
        catch (RedisConnectionException)
        {
            decision = new AdmissionDecision(AdmissionOutcome.Unavailable);
        }
        PurchaseTelemetry.RecordAdmission(decision.Outcome.ToString(), started);
        return decision;
    }

    internal async Task<GateState> InspectAsync(Guid variantId, CancellationToken cancellationToken)
    {
        var fields = (RedisResult[])(await Execute(Inspect, variantId, [], cancellationToken))!;
        return new GateState((string)fields[0]!, (string)fields[1]!);
    }

    internal async Task<bool> ReplaceAsync(Guid variantId, GateState observed, Guid generation, int available,
        TimeSpan lifetime, CancellationToken cancellationToken) =>
        (int)await Execute(Replace, variantId, [observed.State, observed.Generation, generation.ToString("N"),
            available, (long)lifetime.TotalMilliseconds], cancellationToken) == 1;

    private Task<RedisResult> Execute(string script, Guid variantId, RedisValue[] values, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return connection.GetDatabase().ScriptEvaluateAsync(script, [$"purchase:admission:{{{variantId:D}}}"], values)
            .WaitAsync(cancellationToken);
    }

    internal readonly record struct GateState(string State, string Generation)
    {
        public bool Matches(Guid generation) => State == "Ready" &&
            Guid.TryParseExact(Generation, "N", out var current) && generation == current;
    }
}
