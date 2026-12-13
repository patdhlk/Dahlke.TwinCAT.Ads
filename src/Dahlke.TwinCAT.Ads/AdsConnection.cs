using System.Collections.Concurrent;
using System.Globalization;
using TwinCAT;
using TwinCAT.Ads;
using TwinCAT.Ads.SumCommand;
using TwinCAT.Ads.TypeSystem;
using TwinCAT.TypeSystem;
using TwinCAT.ValueAccess;

namespace Dahlke.TwinCAT.Ads;

/// <summary>
/// A connected ADS session wrapping a Beckhoff <see cref="AdsClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Thread safety.</b> All members are safe for concurrent use from any thread; operations on a
/// single connection may interleave freely. No operation blocks another. This is safe because
/// Beckhoff <see cref="AdsClient"/> assigns every outgoing request a unique numeric invoke-id and
/// correlates the response to the pending <see cref="System.Threading.Tasks.TaskCompletionSource{T}"/>
/// via an internal <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}"/>
/// keyed by that id (field <c>_invokeIdDict</c> in <c>AdsClientServer</c>, confirmed by XML
/// documentation in <c>TwinCAT.Ads.xml</c> and by <c>ConcurrentDictionary</c> strings in the
/// shipped binary). The ADS protocol itself multiplexes requests over a single transport channel
/// using those invoke-ids; each async call gets its own id and its own completion task regardless
/// of how many other calls are in-flight.
/// </para>
/// <para>
/// <b>Subscription callbacks.</b> Callbacks registered via
/// <see cref="SubscribeAsync(string,int,Action{string,object?},CancellationToken,TimeSpan?)"/> are invoked on
/// a background thread owned by the underlying ADS client — never the caller's thread. Callbacks
/// must be thread-safe and must not block; an exception thrown by a callback is caught, logged at
/// Warning severity, and does not interrupt the subscription.
/// </para>
/// </remarks>
internal sealed class AdsConnection : IManagedConnection
{
    private readonly AdsClient _client;
    private readonly PlcTargetOptions _options;
    private readonly ILogger<AdsConnection> _logger;
    private readonly object _symbolLoaderLock = new();
    private volatile IDynamicSymbolLoader? _symbolLoader;

    // Liveness: one per connection, it pins the symbol version this connection's handles belong to.
    private readonly PlcReadiness _readiness = new();

    // Type metadata is fixed for a running PLC program, so one read serves the process.
    // Cleared with the symbol loader on disconnect so a download is picked up on reconnect
    // rather than serving a stale map forever.
    private readonly ConcurrentDictionary<string, IReadOnlyList<AdsEnumMember>> _enumCache
        = new(StringComparer.OrdinalIgnoreCase);

    // Generation guard for _enumCache: bumped (before the clear, see Disconnect/ForceDisconnect)
    // every time the cache is cleared. GetEnumMembersAsync captures this before resolving and only
    // commits its result if the generation is still the one it started with. Without this, a
    // resolve already past its cache-miss check when Disconnect/ForceDisconnect runs could still
    // write `_enumCache[typeName] = members` AFTER the clear, resurrecting pre-download numbering
    // into the very cache the clear exists to invalidate. No lock is held across the resolve —
    // only this counter is checked — so a network round-trip is never serialised behind a
    // disconnect.
    private long _enumCacheGeneration;

    public string PlcId { get; }
    public string DisplayName => _options.DisplayName;
    public bool IsConnected => _client.IsConnected;

    public AdsConnection(string plcId, PlcTargetOptions options, ILoggerFactory loggerFactory)
    {
        PlcId = plcId;
        _options = options;
        _logger = loggerFactory.CreateLogger<AdsConnection>();
        _client = new AdsClient();

        // Backstop only — never the effective bound. AdsClient.Timeout is a
        // PER-CLIENT property, but one connection serves operations bounded by
        // TimeoutMs and browses bounded by SymbolBrowseTimeoutMs, so no single
        // value can express both. This library's own CancellationTokenSource and
        // thread-pool race are the authority; this exists so Beckhoff's invisible
        // 5000 ms default cannot preempt either of them.
        //
        // Leaving it unset shipped through 0.5.3 and made SymbolBrowseTimeoutMs's
        // 30000 ms default unreachable: every browse aborted at 5 s with
        // AdsErrorException/ClientSyncTimeOut instead of the documented
        // TimeoutException.
        _client.Timeout = ClientTimeoutBackstopMs(_options);
    }

    /// <summary>
    /// A client-level bound comfortably above every configured per-operation
    /// bound, so it can never fire first.
    /// </summary>
    /// <remarks>
    /// Options validation only enforces <c>TimeoutMs &gt; 0</c> and does not cap
    /// either bound, so a configured value near <see cref="int.MaxValue"/> is
    /// legal input, not just a hypothetical. The doubling is done in
    /// <see langword="long"/> arithmetic and clamped to <see cref="int.MaxValue"/>
    /// rather than left to overflow: a bound that large is already nonsense, but
    /// the constructor must not throw for it.
    /// </remarks>
    private static int ClientTimeoutBackstopMs(PlcTargetOptions options)
    {
        var doubled = (long)Math.Max(options.TimeoutMs, options.SymbolBrowseTimeoutMs) * 2;
        return doubled > int.MaxValue ? int.MaxValue : (int)doubled;
    }

    /// <summary>Test-support: the backstop actually handed to the Beckhoff client.</summary>
    internal int ClientTimeoutMs => _client.Timeout;

    public void Connect()
    {
        var amsNetId = AmsNetId.Parse(_options.AmsNetId);
        _client.Connect(amsNetId, _options.Port);
        _logger.LogInformation("Connected to PLC {PlcId} at {AmsNetId}:{Port}", PlcId, _options.AmsNetId, _options.Port);
    }

    public void Disconnect()
    {
        lock (_symbolLoaderLock) { _symbolLoader = null; }
        // Increment BEFORE clearing: an in-flight GetEnumMembersAsync rechecks the generation
        // right before it writes. Clearing first would leave a window where that write's
        // generation check still passes (not yet bumped) and lands AFTER Clear() with nothing left
        // to invalidate it — see GetEnumMembersAsync's remarks.
        Interlocked.Increment(ref _enumCacheGeneration);
        _enumCache.Clear();
        if (_client.IsConnected)
        {
            _client.Disconnect();
            _logger.LogInformation("Disconnected from PLC {PlcId}", PlcId);
        }
    }

    public void ForceDisconnect()
    {
        lock (_symbolLoaderLock) { _symbolLoader = null; }
        Interlocked.Increment(ref _enumCacheGeneration);
        _enumCache.Clear();
        try { _client.Disconnect(); } catch { /* best effort */ }
    }

    public async Task<T> ReadValueAsync<T>(string symbolPath, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);

        ResultValue<T> result;
        try
        {
            result = await _client.ReadValueAsync<T>(symbolPath, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, symbolPath, PlcId, TimeoutMsFor(timeout));
        }

        if (result.Failed)
            throw new AdsErrorException(
                $"Read of symbol '{symbolPath}' on PLC '{PlcId}' failed: {result.ErrorCode}",
                result.ErrorCode);

        // result.Value is non-null when result.Succeeded (we threw above on failure).
        // The Beckhoff annotation is T? for the nullable-oblivious case; suppress the warning.
        return result.Value!;
    }

    public async Task<object?> ReadValueAsync(string symbolPath, CancellationToken ct, TimeSpan? timeout = null)
    {
        // NOTE: making this a proper async method (not a sync throw + Task.FromResult) is itself a
        // subtle behavioral fix: any synchronous exception (symbol not found) now arrives via the
        // Task rather than being thrown before the task is returned. The facade awaits this method
        // so consumers see no difference in how exceptions surface, but it is safer API practice.

        using var cts = CreateTimeoutCts(ct, timeout);
        var symbolLoader = GetSymbolLoader();

        if (!symbolLoader.Symbols.TryGetInstance(symbolPath, out var symbol) || symbol is not IValueSymbol)
            throw new AdsErrorException($"Symbol '{symbolPath}' not found.", AdsErrorCode.DeviceSymbolNotFound);

        ResultAnyValue result;
        try
        {
            result = await _client.ReadValueAsync(symbol, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Either the caller's token or the timeout CTS fired.
            // Disambiguate: OCE when caller cancelled, TimeoutException when timeout elapsed.
            throw CancellationDisambiguator.CreateException(ct, symbolPath, PlcId, TimeoutMsFor(timeout));
        }

        if (result.Failed)
            throw new AdsErrorException(
                $"Read of symbol '{symbolPath}' on PLC '{PlcId}' failed: {result.ErrorCode}",
                result.ErrorCode);

        return result.Value;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>One read, decoded locally — the same path as <see cref="ReadValuesAsync"/>'s
    /// containers.</b> A struct with members or an array is read ONCE through its symbol's value
    /// accessor, and <see cref="PlcValueDecoder"/> builds the tree from that value's members and
    /// elements; a member or element is read on its own only when the value cannot supply it. An
    /// opaque container keeps the raw client read it passes through. Sharing
    /// <c>ReadForDecodeAsync</c> keeps a single struct read the same shape whether it goes through
    /// this method or through a one-symbol <see cref="ReadValuesAsync"/> batch.
    /// </para>
    /// <para>
    /// <b>Timeout/cancellation.</b> One linked <see cref="CancellationTokenSource"/> bounds the
    /// top-level read AND any struct member / array element read <see cref="PlcValueDecoder"/>
    /// falls back to, exactly as in <see cref="ReadValuesAsync"/>.
    /// Caller cancellation throws <see cref="OperationCanceledException"/>; the per-target
    /// <see cref="PlcTargetOptions.TimeoutMs"/> elapsing throws <see cref="TimeoutException"/> —
    /// both via <see cref="CancellationDisambiguator"/>.
    /// </para>
    /// </remarks>
    public async Task<AdsValueResult> ReadValueWithMetadataAsync(string symbolPath, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);
        var symbolLoader = GetSymbolLoader();

        if (!symbolLoader.Symbols.TryGetInstance(symbolPath, out var symbol) || symbol is not IValueSymbol)
            throw new AdsErrorException($"Symbol '{symbolPath}' not found.", AdsErrorCode.DeviceSymbolNotFound);

        try
        {
            var value = await ReadForDecodeAsync(symbol, symbolPath, cts.Token).ConfigureAwait(false);
            var decoded = await PlcValueDecoder.DecodeAsync(value, symbol, cts.Token).ConfigureAwait(false);

            return AdsValueResult.Success(decoded, symbolPath, symbol.TypeName, symbol.Category.ToString());
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, symbolPath, PlcId, TimeoutMsFor(timeout));
        }
    }

    public Task WriteValueAsync<T>(string symbolPath, T value, CancellationToken ct, TimeSpan? timeout = null)
        => WriteValueAsync(symbolPath, (object)value!, ct, timeout);

    /// <summary>
    /// Writes <paramref name="value"/> to the PLC symbol identified by <paramref name="symbolPath"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Concurrent calls are safe: the underlying <see cref="AdsClient"/> multiplexes requests over
    /// invoke-ids and correlates responses independently. No write lock is held; concurrent writes
    /// to different (or the same) symbols interleave freely at the ADS transport layer.
    /// </para>
    /// <para>
    /// A write the PLC rejects throws <see cref="AdsErrorException"/> carrying the ADS error code —
    /// Beckhoff's <c>WriteSymbolAsync</c> RETURNS its error in <c>ResultWrite</c> rather than
    /// throwing, so completing the <c>await</c> proves nothing on its own. This path discarded that
    /// result until 2026-08-15, when a heartbeat counter written through it froze on a live machine
    /// with every layer above reporting success.
    /// </para>
    /// </remarks>
    public async Task WriteValueAsync(string symbolPath, object value, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);
        try
        {
            var result = await _client.WriteSymbolAsync(symbolPath, value, cts.Token).ConfigureAwait(false);
            if (result.Failed)
                throw new AdsErrorException(
                    $"Write of symbol '{symbolPath}' on PLC '{PlcId}' failed: {result.ErrorCode}",
                    result.ErrorCode);
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, symbolPath, PlcId, TimeoutMsFor(timeout));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>Partitioned: sum command for scalars, individual decode for containers.</b> Resolved
    /// symbols are split by <see cref="ISymbol.Category"/>. Scalars, strings and enums share a
    /// single ADS sum command (<see cref="SumSymbolRead"/>) — one round-trip for the whole
    /// scalar subset. Structs, function blocks and arrays are read and decoded individually via
    /// <see cref="PlcValueDecoder"/> so their full nested tree survives (a bare sum command would
    /// return only an opaque flat value for these, silently losing fidelity). Per-symbol
    /// granularity is preserved either way: each symbol's outcome is reported independently via
    /// its <see cref="AdsValueResult"/>, which also carries the symbol's
    /// <see cref="AdsValueResult.TypeName"/> and <see cref="AdsValueResult.Category"/>.
    /// </para>
    /// <para>
    /// <b>Symbol resolution.</b> Symbols that cannot be resolved on the PLC are recorded — before
    /// either read path runs — as a per-symbol <see cref="AdsValueResult.Failure(Exception, string?)"/> carrying an
    /// <see cref="AdsErrorException"/> with <see cref="AdsErrorCode.DeviceSymbolNotFound"/>; they
    /// are excluded from both the sum command and the container reads. Duplicate paths are
    /// de-duplicated. Resolution happens exactly once per path — the partition classifies the
    /// already-resolved <see cref="ISymbol"/>, it never re-resolves.
    /// </para>
    /// <para>
    /// <b>Whole-batch timeout/cancellation.</b> The timeout and cancellation apply to the entire
    /// batch — the sum command, any top-level container read, AND every recursive struct
    /// member / array element read <see cref="PlcValueDecoder"/> performs — as a single
    /// operation: the same linked <see cref="System.Threading.CancellationTokenSource"/> token is
    /// threaded through <see cref="PlcValueDecoder.DecodeAsync"/> down to each
    /// <see cref="IValueSymbol.ReadValueAsync(CancellationToken)"/> call, so a struct with many
    /// members cannot run past the configured timeout. Caller cancellation throws
    /// <see cref="OperationCanceledException"/>; the per-target
    /// <see cref="PlcTargetOptions.TimeoutMs"/> elapsing throws a <see cref="TimeoutException"/> for
    /// the whole batch — neither is recorded as a per-symbol failure.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, AdsValueResult>> ReadValuesAsync(IEnumerable<string> symbolPaths, CancellationToken ct, TimeSpan? timeout = null)
    {
        // De-dup: a repeated path is read once.
        var paths = symbolPaths.Distinct().ToArray();

        // Empty input shortcut — no ADS call.
        if (paths.Length == 0)
            return new Dictionary<string, AdsValueResult>();

        ct.ThrowIfCancellationRequested();

        var results = new Dictionary<string, AdsValueResult>();
        var symbolLoader = GetSymbolLoader();

        // Resolve symbols; unresolvable ones become per-symbol failures immediately and are
        // excluded from both read paths below. This is the ONLY resolution pass — the partition
        // that follows classifies these already-resolved symbols, it never resolves again.
        var resolved = new Dictionary<string, ISymbol>(paths.Length);

        foreach (var path in paths)
        {
            if (symbolLoader.Symbols.TryGetInstance(path, out var symbol) && symbol is IValueSymbol)
            {
                resolved[path] = symbol;
            }
            else
            {
                results[path] = AdsValueResult.Failure(
                    new AdsErrorException(
                        $"Symbol '{path}' not found on PLC '{PlcId}'.",
                        AdsErrorCode.DeviceSymbolNotFound),
                    path);
            }
        }

        // If nothing to read after filtering, return early — no sum command, no container reads.
        if (resolved.Count == 0)
            return results;

        // Partition: containers need PlcValueDecoder to preserve their nested tree; everything
        // else (scalars, strings, enums) can share one sum command.
        var containers = resolved.Where(kvp => IsContainer(kvp.Value)).ToList();
        var scalars = resolved.Where(kvp => !IsContainer(kvp.Value)).ToList();

        // One timeout/cancellation budget for the whole batch, whether that means one sum
        // command, one container loop, or both.
        using var cts = CreateTimeoutCts(ct, timeout);

        // Scalars: one sum-read round-trip for all of them.
        if (scalars.Count > 0)
        {
            var scalarSymbols = new List<ISymbol>(scalars.Count);
            var scalarPaths = new string[scalars.Count];
            for (var i = 0; i < scalars.Count; i++)
            {
                scalarSymbols.Add(scalars[i].Value);
                scalarPaths[i] = scalars[i].Key;
            }

            ResultSumValues sumResult;
            try
            {
                var sumRead = new SumSymbolRead(_client, scalarSymbols);
                sumResult = await sumRead.ReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Whole-batch: caller cancellation → OCE; timeout → TimeoutException.
                var ex = CancellationDisambiguator.CreateException(ct, $"batch({scalarSymbols.Count} symbols)", PlcId, TimeoutMsFor(timeout));
                if (ex is OperationCanceledException oce)
                    throw oce;
                throw (TimeoutException)ex;
            }

            (string? TypeName, string? Category) ScalarMetadata(string path) =>
                resolved.TryGetValue(path, out var sym) ? (sym.TypeName, sym.Category.ToString()) : (null, null);

            // Map per-symbol results, carrying each symbol's type metadata along.
            var mapped = SumResultMapper.MapReadResults(
                scalarPaths,
                sumResult.Values ?? Array.Empty<object?>(),
                sumResult.SubErrors ?? Array.Empty<AdsErrorCode>(),
                ScalarMetadata);

            foreach (var kvp in mapped)
                results[kvp.Key] = kvp.Value;
        }

        // Containers: read and decode individually so the full nested tree survives.
        foreach (var (path, symbol) in containers)
        {
            try
            {
                // A failed read throws AdsErrorException, which the catch below turns into this
                // symbol's failure without failing the batch.
                var value = await ReadForDecodeAsync(symbol, path, cts.Token).ConfigureAwait(false);
                var decoded = await PlcValueDecoder.DecodeAsync(value, symbol, cts.Token).ConfigureAwait(false);

                results[path] = AdsValueResult.Success(decoded, path, symbol.TypeName, symbol.Category.ToString());
            }
            catch (OperationCanceledException)
            {
                // Whole-batch cancellation/timeout is NOT a per-symbol failure — rethrow.
                var ex = CancellationDisambiguator.CreateException(ct, path, PlcId, TimeoutMsFor(timeout));
                if (ex is OperationCanceledException oce)
                    throw oce;
                throw (TimeoutException)ex;
            }
            catch (Exception ex)
            {
                results[path] = AdsValueResult.Failure(ex, path);
            }
        }

        return results;
    }

    /// <summary>
    /// Stands for "no value in hand" when a struct is decoded from its members alone: it is not an
    /// <see cref="IStructValue"/>, so <see cref="PlcValueDecoder.DecodeAsync"/> reads every member.
    /// </summary>
    private static readonly object MembersOnly = new();

    /// <summary>
    /// Decodes a struct notification's payload without I/O — or reports that it cannot, so the
    /// synchronous handler can choose the off-thread member reads instead of
    /// <see cref="GetNotificationValue"/>'s synchronous whole-struct fallback.
    /// </summary>
    private static bool TryDecodeStructPayload(ISymbol symbol, AdsNotificationEventArgs e, out object? value)
    {
        try
        {
            return NotificationPayload.TryDecodeValue(symbol, e.Data, e.TimeStamp, out value, out _);
        }
        catch (Exception)
        {
            value = null;   // an unanticipated payload shape: decode from the members instead
            return false;
        }
    }

    /// <summary>
    /// Reads a container ONCE, in the shape <see cref="PlcValueDecoder"/> decodes locally. Structs
    /// with members and arrays are read through the symbol's own value accessor, which returns the
    /// single round-trip as a <c>DynamicValue</c> (or an array of element values) whose members and
    /// elements the decoder walks without further I/O; opaque containers keep the raw client read,
    /// since they pass their raw value through. See <see cref="PlcValueDecoder.WantsSymbolicRead"/>.
    /// </summary>
    /// <exception cref="AdsErrorException">The read failed.</exception>
    private async Task<object?> ReadForDecodeAsync(ISymbol symbol, string symbolPath, CancellationToken ct)
    {
        if (PlcValueDecoder.WantsSymbolicRead(symbol) && symbol is IValueSymbol valueSymbol)
        {
            var access = await valueSymbol.ReadValueAsync(ct).ConfigureAwait(false);
            if (access.Failed)
                throw new AdsErrorException(
                    $"Read of symbol '{symbolPath}' on PLC '{PlcId}' failed: {(AdsErrorCode)access.ErrorCode}",
                    (AdsErrorCode)access.ErrorCode);
            return access.Value;
        }

        var read = await _client.ReadValueAsync(symbol, ct).ConfigureAwait(false);
        if (read.Failed)
            throw new AdsErrorException(
                $"Read of symbol '{symbolPath}' on PLC '{PlcId}' failed: {read.ErrorCode}",
                read.ErrorCode);
        return read.Value;
    }

    /// <summary>
    /// Classifies a resolved symbol as a container (struct, function block, union or array) whose
    /// value must be decoded individually via <see cref="PlcValueDecoder"/> to preserve its nested
    /// tree, as opposed to a scalar/string/enum that can share a sum command with other symbols.
    /// Internal (rather than private) so the classification itself — independent of any ADS
    /// round-trip — is directly unit-testable.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Not every remaining category is genuinely scalar.</b> Anything not listed here takes the
    /// sum-command path and is delivered in whatever shape Beckhoff's value factory produced, with
    /// no neutral-tree decode. For <see cref="DataTypeCategory.Primitive"/>,
    /// <see cref="DataTypeCategory.String"/>, <see cref="DataTypeCategory.Enum"/> and
    /// <see cref="DataTypeCategory.SubRange"/> that is exactly right — the factory already yields a
    /// plain .NET value. For four others it is a known, accepted degradation:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>
    ///     <see cref="DataTypeCategory.Alias"/> — an alias to a primitive decodes correctly, but an
    ///     alias to a STRUCT or ARRAY reaches the caller as the factory's own object (a
    ///     <c>DynamicValue</c> or raw <see cref="Array"/>) rather than a neutral tree.
    ///   </description></item>
    ///   <item><description>
    ///     <see cref="DataTypeCategory.Program"/> — a PROGRAM instance is a container of variables;
    ///     it is not projected member-by-member here.
    ///   </description></item>
    ///   <item><description>
    ///     <see cref="DataTypeCategory.Pointer"/> and <see cref="DataTypeCategory.Reference"/> —
    ///     delivered as the raw address / whatever the factory resolves, never dereferenced into a
    ///     tree. <see cref="NotificationPayload"/> separately declines to serve a
    ///     <see cref="DataTypeCategory.Reference"/> from a notification payload at all.
    ///   </description></item>
    /// </list>
    /// <para>
    /// These are NOT routed through the decoder because whether a sub-symbol walk is meaningful
    /// differs per category and could not be established without hardware — and a wrong route would
    /// turn a currently-working pass-through into a failed read. A consumer serialising results
    /// generically should treat a value whose reported
    /// <see cref="AdsValueResult.Category"/> is one of the four above as opaque. Union WAS in this
    /// list and is now decoded: its members are ordinary readable sub-symbols, so the walk is
    /// well defined (see <see cref="PlcValueDecoder.HasMembers"/>).
    /// </para>
    /// </remarks>
    internal static bool IsContainer(ISymbol symbol) =>
        symbol.Category is DataTypeCategory.Struct or DataTypeCategory.FunctionBlock
            or DataTypeCategory.Union or DataTypeCategory.Array;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>One round-trip.</b> All writable symbols are written in a single ADS sum command
    /// (<see cref="SumSymbolWrite"/>) rather than one write per symbol. Per-symbol granularity is
    /// preserved via each symbol's <see cref="AdsValueResult"/>.
    /// </para>
    /// <para>
    /// <b>Pre-filtering.</b> A <see langword="null"/> value is a per-symbol programming error,
    /// recorded as a <see cref="AdsValueResult.Failure(Exception, string?)"/> (an <see cref="ArgumentNullException"/>)
    /// before the sum command and excluded from it. Symbols that cannot be resolved are likewise
    /// recorded as a per-symbol <see cref="AdsErrorException"/> failure with
    /// <see cref="AdsErrorCode.DeviceSymbolNotFound"/> and excluded.
    /// </para>
    /// <para>
    /// <b>Whole-batch timeout/cancellation.</b> As with <see cref="ReadValuesAsync"/>, the timeout
    /// and cancellation apply to the entire batch as a single operation: caller cancellation throws
    /// <see cref="OperationCanceledException"/>; the timeout elapsing throws a
    /// <see cref="TimeoutException"/> for the whole batch.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyDictionary<string, AdsValueResult>> WriteValuesAsync(IReadOnlyDictionary<string, object?> values, CancellationToken ct, TimeSpan? timeout = null)
    {
        // Empty input shortcut — no ADS call.
        if (values.Count == 0)
            return new Dictionary<string, AdsValueResult>();

        ct.ThrowIfCancellationRequested();

        var results = new Dictionary<string, AdsValueResult>();
        var symbolLoader = GetSymbolLoader();

        // Pre-filter: null values and unresolvable symbols are per-symbol failures, excluded from
        // the sum command. Found symbols and their values stay index-aligned.
        var foundSymbols = new List<ISymbol>(values.Count);
        var foundPaths = new List<string>(values.Count);
        var foundValues = new List<object>(values.Count);

        foreach (var (path, value) in values)
        {
            if (value is null)
            {
                results[path] = AdsValueResult.Failure(
                    new ArgumentNullException(
                        $"values[\"{path}\"]",
                        $"Cannot write a null value to symbol '{path}'."),
                    path);
                continue;
            }

            if (symbolLoader.Symbols.TryGetInstance(path, out var symbol) && symbol is IValueSymbol)
            {
                foundSymbols.Add(symbol);
                foundPaths.Add(path);
                foundValues.Add(value);
            }
            else
            {
                results[path] = AdsValueResult.Failure(
                    new AdsErrorException(
                        $"Symbol '{path}' not found on PLC '{PlcId}'.",
                        AdsErrorCode.DeviceSymbolNotFound),
                    path);
            }
        }

        // If nothing to write after filtering, return early — no sum command.
        if (foundSymbols.Count == 0)
            return results;

        // One sum-write round-trip — no serialization lock needed; AdsClient multiplexes
        // concurrent requests via invoke-ids (see class remarks).
        using var cts = CreateTimeoutCts(ct, timeout);
        ResultSumCommand sumResult;
        try
        {
            var sumWrite = new SumSymbolWrite(_client, foundSymbols);
            sumResult = await sumWrite.WriteAsync([.. foundValues], cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Whole-batch: caller cancellation → OCE; timeout → TimeoutException.
            var ex = CancellationDisambiguator.CreateException(ct, $"batch({foundSymbols.Count} symbols)", PlcId, TimeoutMsFor(timeout));
            if (ex is OperationCanceledException oce)
                throw oce;
            throw (TimeoutException)ex;
        }

        // Map per-symbol results.
        var mapped = SumResultMapper.MapWriteResults(
            [.. foundPaths],
            sumResult.SubErrors ?? Array.Empty<AdsErrorCode>());

        foreach (var kvp in mapped)
            results[kvp.Key] = kvp.Value;

        return results;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Resolution goes through the same <see cref="GetSymbolLoader"/> dynamic tree every other
    /// symbol operation uses; the RPC capability is the resolved symbol's own
    /// <see cref="IRpcCallableInstance"/> facet, which only a function-block or program instance
    /// carries. A symbol that resolves but lacks it is a caller mistake, not an ADS failure, so it
    /// throws <see cref="InvalidOperationException"/> rather than an
    /// <see cref="AdsErrorException"/>.
    /// </para>
    /// <para>
    /// Timeout/cancellation follow the shape of every other operation here: one linked
    /// <see cref="CancellationTokenSource"/> bounds the call, and
    /// <see cref="CancellationDisambiguator"/> decides whether the caller cancelled
    /// (<see cref="OperationCanceledException"/>) or the per-target timeout elapsed
    /// (<see cref="TimeoutException"/>).
    /// </para>
    /// </remarks>
    public async Task<AdsRpcResult> InvokeRpcMethodAsync(
        string symbolPath, string methodName, object?[] parameters, CancellationToken ct, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(symbolPath);
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(parameters);

        using var cts = CreateTimeoutCts(ct, timeout);
        var symbolLoader = GetSymbolLoader();

        if (!symbolLoader.Symbols.TryGetInstance(symbolPath, out var symbol))
            throw new AdsErrorException($"Symbol '{symbolPath}' not found.", AdsErrorCode.DeviceSymbolNotFound);

        if (symbol is not IRpcCallableInstance rpc)
            throw new InvalidOperationException(
                $"Symbol '{symbolPath}' on PLC '{PlcId}' is not RPC-callable, so method " +
                $"'{methodName}' cannot be invoked on it. RPC requires a function block or " +
                "program instance whose method carries {attribute 'TcRpcEnable'}.");

        ResultRpcMethodAccess result;
        try
        {
            // Beckhoff annotates inParameters as object[]? — a NON-nullable element type — but a
            // PLC method may legitimately take an argument this library models as object?, so the
            // public signature keeps object?[]. The two are the same type at runtime (nullability
            // is erased), so an explicit cast converts the annotation without suppressing anything.
            result = await rpc.InvokeRpcMethodAsync(methodName, (object[])parameters, cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, symbolPath, PlcId, TimeoutMsFor(timeout));
        }

        if (result.Failed)
            // ResultRpcMethodAccess derives from the protocol-NEUTRAL TwinCAT.ValueAccess.ResultAccess,
            // whose ErrorCode is a plain int — unlike the Ads-specific results elsewhere in this file,
            // which already carry an AdsErrorCode. The value is an ADS error code either way; the cast
            // only restores the type the neutral base erased.
            throw new AdsErrorException(
                $"RPC '{methodName}' on symbol '{symbolPath}' on PLC '{PlcId}' failed: {(AdsErrorCode)result.ErrorCode}",
                (AdsErrorCode)result.ErrorCode);

        return new AdsRpcResult(
            result.ReturnValue,
            result.OutParameters is null ? [] : [.. result.OutParameters]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Resolution goes through the same <see cref="GetSymbolLoader"/> dynamic tree every other
    /// symbol operation uses, but reads its <c>DataTypes</c> collection rather than
    /// <c>Symbols</c> — enum members are TYPE metadata, not an instance path, so
    /// there is no symbol to resolve. A type that resolves but is not an enum is a caller
    /// mistake, not an ADS failure, so it throws <see cref="InvalidOperationException"/> rather
    /// than an <see cref="AdsErrorException"/> — mirroring <see cref="InvokeRpcMethodAsync"/>'s
    /// non-RPC-callable case.
    /// </para>
    /// <para>
    /// <b>Cached for the connection's lifetime.</b> A running PLC program's type metadata is
    /// fixed, so the result is cached the first time a given type is resolved and every later
    /// call returns it with no further ADS round-trip. The cache is cleared alongside the symbol
    /// loader on <see cref="Disconnect"/>/<see cref="ForceDisconnect"/>, so a reconnect after a
    /// PLC download picks up the new numbering rather than serving a stale map for the process's
    /// lifetime.
    /// </para>
    /// <para>
    /// <b>Generation-guarded write.</b> A call already past the cache-miss check below when a
    /// concurrent <see cref="Disconnect"/>/<see cref="ForceDisconnect"/> clears the cache must not
    /// resurrect its (now potentially stale, pre-download) result into the cache afterwards — that
    /// would defeat the very clear this method's caching depends on. <c>_enumCacheGeneration</c> is
    /// captured before resolving and rechecked immediately before the write; a mismatch means a
    /// clear happened while this call was in flight, so the result is still returned to THIS
    /// caller but is not cached. No lock is held across the resolve, so this never serialises an
    /// ADS round-trip behind a disconnect.
    /// </para>
    /// <para>
    /// <b>Bounded, and off the caller's thread.</b> Resolution is entirely SYNCHRONOUS Beckhoff
    /// work — the first touch of <c>DataTypes</c> triggers the type-system upload, a network
    /// round-trip on a cold connection — so running it inline would block the awaiting thread for
    /// as long as the PLC took, with no token able to interrupt it and the documented
    /// <see cref="TimeoutException"/> unreachable. It runs on the thread pool instead, awaited
    /// through one linked <see cref="CancellationTokenSource"/>, with
    /// <see cref="CancellationDisambiguator"/> deciding caller-cancellation
    /// (<see cref="OperationCanceledException"/>) from the elapsed per-target timeout
    /// (<see cref="TimeoutException"/>) — the same shape as every other operation here.
    /// The honest limit: Beckhoff's upload itself has no cancellation, so what the bound buys is
    /// that the CALLER stops waiting. The abandoned resolve runs to completion on its own thread
    /// and discards its result; it never reaches the cache, because only the awaiting path
    /// writes there.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<AdsEnumMember>> GetEnumMembersAsync(string typeName, CancellationToken ct, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ct.ThrowIfCancellationRequested();

        if (_enumCache.TryGetValue(typeName, out var cached))
            return cached;

        var generationAtStart = Volatile.Read(ref _enumCacheGeneration);

        using var cts = CreateTimeoutCts(ct, timeout);

        // CancellationToken.None on Task.Run deliberately: its token only decides whether the
        // work is ever SCHEDULED, and once the upload is under way nothing can abort it. The
        // bound that matters is the WaitAsync below.
        var resolve = Task.Run(() => ResolveEnumMembers(typeName), CancellationToken.None);

        AdsEnumMember[] members;
        try
        {
            members = await resolve.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Nothing awaits `resolve` after this, so observe whatever it faults with rather
            // than leaving an unobserved task exception to surface elsewhere.
            _ = resolve.ContinueWith(
                static abandoned => _ = abandoned.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            throw CancellationDisambiguator.CreateException(ct, typeName, PlcId, TimeoutMsFor(timeout));
        }

        // Only commit if no Disconnect/ForceDisconnect cleared the cache while this call was
        // resolving (see the generation-guarded-write remarks above). Either way THIS caller
        // still gets its freshly-resolved result — only the cache write is skipped.
        if (Volatile.Read(ref _enumCacheGeneration) == generationAtStart)
            _enumCache[typeName] = members;

        return members;
    }

    /// <summary>
    /// The blocking half of <see cref="GetEnumMembersAsync"/>: find the type among the symbol
    /// loader's data types and project its members. Every line of it is synchronous Beckhoff
    /// work, which is precisely why its caller runs it on the thread pool rather than inline.
    /// </summary>
    private AdsEnumMember[] ResolveEnumMembers(string typeName)
    {
        var symbolLoader = GetSymbolLoader();

        // Bare or behind a library namespace (deaBasics.deaReturnType): see EnumTypeNames.
        EnumTypeNames.TryFind(symbolLoader.DataTypes, d => d.Name, typeName, PlcId, out var dataType);

        if (dataType is null)
            throw new AdsErrorException(
                $"Data type '{typeName}' was not found on PLC '{PlcId}'.",
                AdsErrorCode.DeviceSymbolNotFound);

        if (dataType is not IEnumType enumType)
            throw new InvalidOperationException(
                $"Data type '{typeName}' on PLC '{PlcId}' is not an enumeration " +
                $"(category {dataType.Category}), so its members cannot be resolved.");

        return enumType.EnumValues
            .Select(v => new AdsEnumMember(v.Name, Convert.ToInt64(v.Value, CultureInfo.InvariantCulture)))
            .ToArray();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A failed read throws rather than returning <c>result.State.AdsState</c>. Beckhoff's
    /// <c>ReadStateAsync</c> uses the non-throwing Result pattern, so a failure yields a result
    /// whose <c>State</c> is <c>default</c> — and <c>default(AdsState)</c> is
    /// <see cref="AdsState.Invalid"/>, a perfectly ordinary-looking enum member. Returning it would
    /// hand a consumer rendering PLC state a value indistinguishable from one the device actually
    /// reported. This mirrors <see cref="GetDeviceInfoAsync"/>.
    /// </remarks>
    public async Task<AdsState> GetAdsStateAsync(CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);
        ResultReadDeviceState result;
        try
        {
            result = await _client.ReadStateAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, "AdsState", PlcId, TimeoutMsFor(timeout));
        }

        if (result.Failed)
            throw new AdsErrorException(
                $"Read of ADS state on PLC '{PlcId}' failed: {result.ErrorCode}",
                result.ErrorCode);

        return result.State.AdsState;
    }

    /// <inheritdoc />
    public async Task<AdsDeviceInfo> GetDeviceInfoAsync(CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);

        ResultDeviceInfo result;
        try
        {
            result = await _client.ReadDeviceInfoAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, "<device-info>", PlcId, TimeoutMsFor(timeout));
        }

        if (result.Failed)
            throw new AdsErrorException(
                $"Read of device info on PLC '{PlcId}' failed: {result.ErrorCode}",
                result.ErrorCode);

        var info = result.DeviceInfo;
        var v = info.Version;
        return new AdsDeviceInfo(info.Name, $"{v.Version}.{v.Revision}.{v.Build}");
    }

    /// <inheritdoc />
    public async Task WriteControlAsync(AdsState state, ushort deviceState, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);

        try
        {
            var result = await _client.WriteControlAsync(state, deviceState, cts.Token).ConfigureAwait(false);
            if (result.Failed)
                throw new AdsErrorException(
                    $"WriteControl to state '{state}' on PLC '{PlcId}' failed: {result.ErrorCode}",
                    result.ErrorCode);
        }
        catch (OperationCanceledException)
        {
            throw CancellationDisambiguator.CreateException(ct, $"<write-control:{state}>", PlcId, TimeoutMsFor(timeout));
        }
    }

    /// <summary>
    /// Checks whether the connection is actually functional (not just IsConnected): ReadState answers, and for a PLC
    /// runtime (<see cref="PlcTargetOptions.Readiness"/>) the PLC is in Run or Stop and its symbol version is readable
    /// and still the one this connection first saw (<see cref="PlcReadiness"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A failed read is reported as "not alive", never thrown.</b> This is a liveness probe: the
    /// pool's health loop treats <see langword="false"/> as "reconnect this target" and logs it as
    /// such, so a failure has a defined, quiet home. Throwing would push the same condition into
    /// the loop's generic connection-error handler, where it reads as an unexpected fault rather
    /// than the routine outcome it is. It would also contradict this method's own summary.
    /// </para>
    /// <para>
    /// Beckhoff's <c>ReadStateAsync</c> uses the non-throwing Result pattern, so a device that
    /// answers with an error code completes the task normally — the <c>catch</c> alone never sees
    /// it, and every unreachable-but-connected PLC was reported alive. <c>result.Failed</c> is
    /// therefore checked explicitly.
    /// </para>
    /// </remarks>
    public async Task<bool> IsAliveAsync(CancellationToken ct)
    {
        if (!_client.IsConnected) return false;
        try
        {
            // The pool's own liveness probe, never a consumer call, so there is no per-call
            // override to honour — always the target's configured bound.
            using var cts = CreateTimeoutCts(ct, timeout: null);
            var result = await _client.ReadStateAsync(cts.Token).ConfigureAwait(false);

            if (result.Failed)
            {
                // The pool logs the health-check failure itself; this names the error code behind
                // it, which is the part that would otherwise be lost.
                _logger.LogDebug(
                    "Liveness read on PLC {PlcId} reported {ErrorCode}; treating the connection as not alive.",
                    PlcId, result.ErrorCode);
                return false;
            }

            // A device without a symbol table (system service, NC, I/O): the state answer is the whole verdict.
            if (PlcReadiness.Resolve(_options.Readiness, _options.Port) == TargetReadiness.DeviceState)
                return true;

            var read = await _client.ReadAsync((uint)AdsReservedIndexGroup.SymbolVersion, 0, 1, cts.Token)
                .ConfigureAwait(false);
            byte? symbolVersion = read.Failed || read.Data.Length < 1 ? null : read.Data.Span[0];
            var pinned = _readiness.PinnedSymbolVersion;
            switch (_readiness.Judge(result.State.AdsState, symbolVersion))
            {
                case PlcReadiness.Verdict.Ready:
                    return true;
                case PlcReadiness.Verdict.SymbolTableChanged:
                    _logger.LogInformation(
                        "PLC {PlcId}: the symbol table changed (version {Old} -> {New}: activation, download or online change); reconnecting.",
                        PlcId, pinned, symbolVersion);
                    return false;
                case PlcReadiness.Verdict.NotRunning:
                    _logger.LogDebug(
                        "PLC {PlcId} is in {AdsState}, not Run or Stop; treating the connection as not alive.",
                        PlcId, result.State.AdsState);
                    return false;
                default:
                    _logger.LogDebug(
                        "PLC {PlcId}: the symbol version cannot be read ({ErrorCode}); no program loaded yet, treating the connection as not alive.",
                        PlcId, read.ErrorCode);
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public async Task<IDisposable> SubscribeAsync(string symbolPath, int cycleTimeMs, Action<string, object?> callback, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);
        var symbol = _client.ReadSymbol(symbolPath);
        var settings = new NotificationSettings(AdsTransMode.OnChange, cycleTimeMs, 0);
        var notificationHandle = await _client.AddDeviceNotificationAsync(
            symbolPath, symbol.ByteSize, settings, null, cts.Token).ConfigureAwait(false);

        // Per-subscription latch for GetNotificationValue's diagnostic — see its remarks. Local to
        // this registration so the report is once per subscription, not once per notification.
        var payloadFallbackReported = 0;

        var handler = new EventHandler<AdsNotificationEventArgs>((_, e) =>
        {
            if (e.Handle != notificationHandle.Handle) return;
            try
            {
                var loader = GetSymbolLoader();
                object? value = null;
                if (loader.Symbols.TryGetInstance(symbolPath, out var sym) && sym is IValueSymbol vs)
                    value = GetNotificationValue(vs, e.Data, e.TimeStamp, ref payloadFallbackReported);
                callback(symbolPath, value);
            }
            catch (Exception ex)
            {
                // LogBestEffort, like the typed overload: this runs on the ADS notification thread,
                // so a throwing logging provider would escape into Beckhoff's event dispatch — and
                // this catch exists precisely to stop a failure here tearing the subscription down.
                LogBestEffort(() => _logger.LogWarning(ex, "Notification error for {Symbol}", symbolPath));
            }
        });

        _client.AdsNotification += handler;

        return new NotificationSubscription(() =>
        {
            _client.AdsNotification -= handler;
            try { _client.DeleteDeviceNotification(notificationHandle.Handle); }
            catch (Exception ex)
            {
                LogBestEffort(() => _logger.LogWarning(ex, "Error deleting notification for {Symbol}", symbolPath));
            }
        });
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>Type name and timestamp.</b> <see cref="AdsNotification.TypeName"/> comes from the
    /// symbol resolved once at registration; <see cref="AdsNotification.Timestamp"/> is
    /// <see cref="AdsNotificationEventArgs.TimeStamp"/> — the time the PLC put on the
    /// notification, not the moment this process saw it.
    /// </para>
    /// <para>
    /// <b>Decoding inside a synchronous handler.</b> The ADS notification handler is a
    /// synchronous <see cref="EventHandler{TEventArgs}"/> and so cannot await
    /// <see cref="PlcValueDecoder.DecodeAsync"/>, which may fall back to reading a member or
    /// element over ADS. Blocking on it here (<c>GetAwaiter().GetResult()</c>) would stall the ADS
    /// notification thread for the whole decode, and an <c>async void</c> handler would let
    /// exceptions escape the <c>try</c>/<c>catch</c> that keeps a faulty callback from tearing the
    /// subscription down. So the handler splits by shape:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>
    ///     Everything the payload's value supplies completely — scalars, strings, enums, opaque
    ///     structs, and structs, function blocks and arrays whose payload decodes to a
    ///     <c>DynamicValue</c> carrying every member and element — decodes with NO I/O via
    ///     <see cref="PlcValueDecoder.TryDecodeWithoutReads"/> and is delivered inline, on the
    ///     notification thread, exactly like the untyped overload.
    ///   </description></item>
    ///   <item><description>
    ///     A container with a member or element the value does not carry is decoded by
    ///     <see cref="PlcValueDecoder.DecodeAsync"/> on the thread pool, which reads just those
    ///     over ADS, and delivered when it completes — see
    ///     <see cref="DeliverDecodedContainerInBackground"/>.
    ///   </description></item>
    /// </list>
    /// <para>
    /// <b>No ADS I/O on the notification thread — with one documented exception.</b> The value
    /// itself comes from <see cref="AdsNotificationEventArgs.Data"/> — see
    /// <see cref="GetNotificationValue"/> and <see cref="NotificationPayload"/> — so no path above
    /// reads the symbol back to learn what changed. The offload above therefore remains only for
    /// what the payload's value cannot give: a member or element that has to be read from its own
    /// sub-symbol.
    /// The exception is a symbol whose payload cannot serve at all — chiefly one with EXTERNAL DATA
    /// REFERENCES, whose value does not live entirely in its own storage. For those,
    /// <see cref="GetNotificationValue"/> falls back to a synchronous <c>ReadValue()</c> on the
    /// notification thread, permanently and for every notification of that subscription, and says
    /// so in the log once per subscription. Do not read the heading above as unconditional: a
    /// subscriber whose symbol falls in that class still pays a round-trip per notification, exactly
    /// as every subscriber did before Task 10.
    /// </para>
    /// <para>
    /// <b>Disposal.</b> Disposing the returned handle cancels a token the offloaded decode
    /// observes, so an in-flight container decode aborts its remaining member reads and does NOT
    /// deliver. See <see cref="DeliverDecodedContainerInBackground"/> for the one residual window
    /// this leaves — the same instruction-level window the inline path (and the untyped overload)
    /// already has.
    /// </para>
    /// </remarks>
    public async Task<IDisposable> SubscribeAsync(string symbolPath, int cycleTimeMs,
        Action<AdsNotification> callback, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cts = CreateTimeoutCts(ct, timeout);
        var symbol = _client.ReadSymbol(symbolPath);
        var typeName = symbol.TypeName;
        var settings = new NotificationSettings(AdsTransMode.OnChange, cycleTimeMs, 0);
        var notificationHandle = await _client.AddDeviceNotificationAsync(
            symbolPath, symbol.ByteSize, settings, null, cts.Token).ConfigureAwait(false);

        // Cancelled by the returned handle's disposal. This is what lets an offloaded container
        // decode — which can outlive the notification handler by many member reads — learn that
        // its subscriber is gone, abort its remaining reads, and skip delivery. Captured as a
        // token (a struct) below so the delivery path never touches the source itself.
        var disposal = new CancellationTokenSource();
        var disposalToken = disposal.Token;

        // Per-subscription latch for GetNotificationValue's diagnostic — see its remarks. Local to
        // this registration so the report is once per subscription, not once per notification.
        var payloadFallbackReported = 0;

        var handler = new EventHandler<AdsNotificationEventArgs>((_, e) =>
        {
            if (e.Handle != notificationHandle.Handle) return;
            try
            {
                var loader = GetSymbolLoader();
                if (!loader.Symbols.TryGetInstance(symbolPath, out var sym) || sym is not IValueSymbol vs)
                {
                    // Same as the untyped overload: an unresolvable symbol yields a null value
                    // rather than a dropped notification.
                    callback(new AdsNotification(symbolPath, null, typeName, e.TimeStamp));
                    return;
                }

                // Decoded from the notification's own payload — the same shared, zero-I/O step the
                // untyped overload takes. For a struct or array this is a DynamicValue carrying
                // every member and element.
                object? raw;
                if (PlcValueDecoder.HasMembers(sym))
                {
                    if (!TryDecodeStructPayload(sym, e, out raw))
                    {
                        // A struct whose payload cannot serve (external data references, chiefly):
                        // GetNotificationValue's fallback would read the WHOLE struct synchronously
                        // on the ADS notification thread. Read its members off that thread instead.
                        DeliverDecodedContainerInBackground(
                            symbolPath, MembersOnly, sym, typeName, e.TimeStamp, callback, disposalToken);
                        return;
                    }
                }
                else
                {
                    raw = GetNotificationValue(vs, e.Data, e.TimeStamp, ref payloadFallbackReported);
                }

                if (PlcValueDecoder.TryDecodeWithoutReads(raw, sym, out var value))
                {
                    callback(new AdsNotification(symbolPath, value, typeName, e.TimeStamp));
                    return;
                }

                // Some member or element is not in the payload's value and must be read from its
                // sub-symbol, so the decode itself must not run on the ADS notification thread.
                DeliverDecodedContainerInBackground(
                    symbolPath, raw, sym, typeName, e.TimeStamp, callback, disposalToken);
            }
            catch (Exception ex)
            {
                LogBestEffort(() => _logger.LogWarning(ex, "Notification error for {Symbol}", symbolPath));
            }
        });

        _client.AdsNotification += handler;

        return new NotificationSubscription(() =>
        {
            // Signal first: an in-flight offloaded decode should stop reading members as early as
            // possible, and must not deliver once we return from here.
            disposal.Cancel();

            _client.AdsNotification -= handler;
            try { _client.DeleteDeviceNotification(notificationHandle.Handle); }
            catch (Exception ex)
            {
                LogBestEffort(() => _logger.LogWarning(ex, "Error deleting notification for {Symbol}", symbolPath));
            }

            // `disposal` is deliberately NOT disposed. An offloaded decode may still hold a
            // CancellationTokenSource linked to it, and disposing a source whose token others
            // have linked from is exactly the shape that throws ObjectDisposedException on the
            // delivery path. Once cancelled it holds no timer and — after its linked children
            // dispose — no registrations, so leaving it to the GC costs one small object per
            // disposed subscription and removes a race. NotificationSubscription guarantees this
            // whole action runs at most once.
        });
    }

    /// <summary>
    /// Obtains the changed value for one notification — the single value-decode step BOTH
    /// <c>SubscribeAsync</c> overloads share. Normally decodes
    /// <see cref="AdsNotificationEventArgs.Data"/> in place with no ADS I/O; falls back to reading
    /// the symbol only when the payload cannot serve.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The result is in Beckhoff's own shape — whatever <c>ReadValue()</c> would have returned —
    /// which is what the untyped overload delivers directly and what
    /// <see cref="PlcValueDecoder"/> consumes for the typed one. See
    /// <see cref="NotificationPayload"/> for why decoding the payload is equivalent to the read and
    /// for the one case (external data references) it cannot cover.
    /// </para>
    /// <para>
    /// <b>The fallback read is deliberate, not a leftover.</b> A notification handler that dropped
    /// the notification instead would be strictly worse than the round-trip this method exists to
    /// avoid, so both a refusal and anything unexpected thrown by the payload decode end in the
    /// same place the code was before Task 10: one <c>ReadValue()</c> — synchronous, not
    /// cancellable, and not bounded by <see cref="PlcTargetOptions.TimeoutMs"/>, on the ADS
    /// notification thread.
    /// </para>
    /// <para>
    /// <b>The fallback is reported, exactly once per subscription.</b> Because a refusal is a
    /// property of the symbol rather than of one notification (see
    /// <see cref="NotificationPayloadRefusal"/>), falling back is permanent for that subscription:
    /// every notification it ever delivers pays the round-trip. Left silent, a deployment where the
    /// payload never serves — say a symbol loader that yields no value accessor — would lose this
    /// whole optimisation with nothing to observe, and the claim that no notification path performs
    /// ADS I/O would be unfalsifiable in the field. So the FIRST fallback per subscription is
    /// logged, naming the reason, and later ones are silent: <paramref name="fallbackReported"/> is
    /// a latch owned by the registration, not by this connection. A refusal is logged at
    /// Information — it is a shape this code recognised and handled, and the operator's lever is
    /// deployment or symbol choice, not an error to chase — while an exception out of the decode is
    /// a Warning, being a shape that was not anticipated. Both go through
    /// <see cref="LogBestEffort"/>: a throwing logging provider must not cost us the fallback.
    /// </para>
    /// <para>
    /// Internal rather than private so that "the payload is preferred and the round-trip really is
    /// gone" is covered by tests instead of inspection — the same seam reasoning as
    /// <see cref="DeliverDecodedContainerInBackground"/> and <see cref="SetSymbolLoaderForTesting"/>,
    /// and the reason this takes the payload and timestamp rather than the
    /// <see cref="AdsNotificationEventArgs"/> they come from (which cannot be constructed outside
    /// the ADS client). Production code reaches it only from the two notification handlers above.
    /// </para>
    /// </remarks>
    /// <param name="symbol">The resolved symbol the notification is registered for.</param>
    /// <param name="payload">The notification's raw bytes.</param>
    /// <param name="timestamp">The notification's own timestamp.</param>
    /// <param name="fallbackReported">
    /// A 0/1 latch owned by the subscription, so the fallback diagnostic is emitted once for it
    /// rather than once per notification. Exchanged atomically, since a caller may re-enter the
    /// handler.
    /// </param>
    internal object? GetNotificationValue(IValueSymbol symbol, ReadOnlyMemory<byte> payload,
        DateTimeOffset timestamp, ref int fallbackReported)
    {
        try
        {
            if (NotificationPayload.TryDecodeValue(symbol, payload, timestamp, out var fromPayload, out var refusal))
                return fromPayload;

            if (Interlocked.Exchange(ref fallbackReported, 1) == 0)
            {
                // NoValueFactory and NotAValueSymbol should both be UNREACHABLE under
                // SymbolsLoadMode.DynamicTree, the only mode this type loads symbols in — so they
                // are not "the symbol's shape", they are "the assumption this decode rests on has
                // stopped holding". That is precisely the signal a breaking Beckhoff change would
                // produce, and with all 9 hardware facts skipping in CI and the unit tests decoding
                // against stubs this library defines itself, this log line is the only place it can
                // surface. Reported at Warning, naming the hypothesis, so it is not filed alongside
                // the benign ExternalDataReferences case.
                if (refusal is NotificationPayloadRefusal.NoValueFactory
                    or NotificationPayloadRefusal.NotAValueSymbol)
                {
                    LogBestEffort(() => _logger.LogWarning(
                        "Notifications for {Symbol} cannot be served from the notification payload ({Reason}); every one will read the symbol instead. This refusal is expected to be UNREACHABLE under SymbolsLoadMode.DynamicTree, which is the only mode this library loads symbols in — the resolved symbol exposed no value accessor, or no raw value at all. The likeliest explanation is a change in the Beckhoff client's symbol or value-accessor contract, so check the resolved Beckhoff.TwinCAT.Ads version before treating this as a deployment or symbol-choice problem.",
                        symbol.InstancePath, refusal));
                }
                else
                {
                    // ExternalDataReferences and NotTheWholeValue are the symbol's own declared
                    // shape: nothing is wrong, the operator's only lever is symbol choice, and the
                    // cost is a round-trip per notification.
                    LogBestEffort(() => _logger.LogInformation(
                        "Notifications for {Symbol} cannot be served from the notification payload ({Reason}); every one will read the symbol instead",
                        symbol.InstancePath, refusal));
                }
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref fallbackReported, 1) == 0)
                LogBestEffort(() => _logger.LogWarning(
                    ex, "Decoding the notification payload for {Symbol} failed; reading the symbol instead", symbol.InstancePath));
        }

        return symbol.ReadValue();
    }

    /// <summary>
    /// Decodes a container notification value off the ADS notification thread and delivers the
    /// resulting <see cref="AdsNotification"/> when the decode completes, carrying
    /// <paramref name="timestamp"/> — the time of the change being reported, captured before the
    /// hand-off, NOT the time the decode finished.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Disposal wins.</b> <paramref name="disposed"/> is cancelled when the subscription handle
    /// is disposed. It is linked into the decode's own timeout source, so disposal aborts the
    /// remaining member/element reads instead of letting them run to completion for a value nobody
    /// will receive, and it is re-checked before <paramref name="callback"/> is invoked. This keeps
    /// the untyped overload's promise that a callback never fires after disposal COMPLETES from
    /// being weakened by a decode that can span many round-trips. One residual window remains — a
    /// dispose landing between that check and the invocation — which is the same instruction-level
    /// window the inline path already has, since detaching an event handler does not wait for a
    /// handler already running.
    /// </para>
    /// <para>
    /// <b>Never faults.</b> The work runs as a <see cref="Task"/> (never <c>async void</c>) whose
    /// body catches everything, matching the notification handler's contract that a failure must
    /// not tear down the subscription. Logging goes through <see cref="LogBestEffort"/>,
    /// which cannot itself throw — a logging provider failing mid-teardown would otherwise fault
    /// this discarded task and surface as an unobserved task exception. The decode is bounded by
    /// the target's <see cref="PlcTargetOptions.TimeoutMs"/>, like every other multi-read decode
    /// in this type.
    /// </para>
    /// <para>
    /// Internal rather than private so the disposal and delivery behaviour above is directly
    /// unit-testable without a connected <see cref="AdsClient"/> — the same reasoning as
    /// <see cref="IsContainer"/> and <see cref="SetSymbolLoaderForTesting"/>. Production code
    /// reaches it only from the notification handler in
    /// <see cref="SubscribeAsync(string, int, Action{AdsNotification}, CancellationToken, TimeSpan?)"/>.
    /// </para>
    /// </remarks>
    internal void DeliverDecodedContainerInBackground(string symbolPath, object? raw, ISymbol symbol,
        string typeName, DateTimeOffset timestamp, Action<AdsNotification> callback,
        CancellationToken disposed)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // The target's configured bound, never a WithTimeout scope's. A scope bounds the
                // REGISTRATION call — the only part the caller awaits — and does not follow the
                // subscription into its callbacks, which outlive the scoped view that created
                // them and fire for as long as the handle is held.
                using var cts = CreateTimeoutCts(disposed, timeout: null);
                var value = await PlcValueDecoder.DecodeAsync(raw, symbol, cts.Token).ConfigureAwait(false);

                // The handle may have been disposed while we decoded. Delivering now would push a
                // value into a subscriber that has already torn its sink down — and the failure
                // would be swallowed and logged in here, invisible to that subscriber.
                if (disposed.IsCancellationRequested)
                    return;

                callback(new AdsNotification(symbolPath, value, typeName, timestamp));
            }
            catch (OperationCanceledException) when (disposed.IsCancellationRequested)
            {
                // Disposed mid-decode: the expected outcome of the cancellation above, not a fault.
            }
            catch (Exception ex)
            {
                LogBestEffort(() => _logger.LogWarning(ex, "Notification error for {Symbol}", symbolPath));
            }
        });
    }

    /// <summary>
    /// Runs <paramref name="log"/>, swallowing anything the logging provider itself throws.
    /// </summary>
    /// <remarks>
    /// A provider can throw while the host is tearing down (disposed sinks, closed files). On the
    /// offloaded notification-delivery path that exception would escape the <c>catch</c> that is
    /// supposed to contain failures, fault a deliberately-discarded <see cref="Task"/>, and
    /// resurface as an unobserved task exception — which on a host configured with
    /// <c>ThrowUnobservedTaskExceptions</c> crashes the process for something this library cannot
    /// control (the same hazard <see cref="LogIfAbandonedBrowseFails"/> exists to avoid).
    /// Diagnostics on the notification path are strictly best-effort; delivery correctness is not.
    /// The callback takes the log statement rather than a message template so each call site keeps
    /// a compile-time-constant template.
    /// </remarks>
    private static void LogBestEffort(Action log)
    {
        try
        {
            log();
        }
        catch
        {
            // Nothing safe left to report it to.
        }
    }

    /// <summary>
    /// Typed subscription: wraps <paramref name="callback"/> with
    /// <see cref="TypedCallbackAdapter.Wrap{T}"/> and delegates to the untyped
    /// <see cref="SubscribeAsync(string, int, Action{string, object?}, CancellationToken, TimeSpan?)"/>. Each notification value is converted to
    /// <typeparamref name="T"/> with the same rules as
    /// <see cref="ReadValueAsync{T}(string, CancellationToken, TimeSpan?)"/>; an unconvertible value
    /// is dropped with a Warning rather than delivered.
    /// </summary>
    public Task<IDisposable> SubscribeAsync<T>(string symbolPath, int cycleTimeMs, Action<string, T?> callback, CancellationToken ct, TimeSpan? timeout = null)
        => SubscribeAsync(symbolPath, cycleTimeMs, TypedCallbackAdapter.WrapDecoded(callback, _logger), ct, timeout);

    /// <inheritdoc />
    public Task<IReadOnlyList<AdsSymbolInfo>> GetSymbolTreeAsync(string? parentPath, CancellationToken ct, TimeSpan? timeout = null)
        => GetSymbolsAsync(parentPath, includeChildren: true, ct, timeout);

    /// <inheritdoc />
    public Task<IReadOnlyList<AdsSymbolInfo>> GetSymbolsAsync(string? parentPath, bool includeChildren, CancellationToken ct, TimeSpan? timeout = null)
        => RunBrowseAsync(() =>
        {
            var loader = GetSymbolLoader();

            ISymbolCollection<ISymbol> symbols;
            if (parentPath is null || parentPath.Length == 0)
            {
                symbols = loader.Symbols;
            }
            else
            {
                if (!loader.Symbols.TryGetInstance(parentPath, out var parent))
                    throw new AdsErrorException($"Symbol '{parentPath}' not found.", AdsErrorCode.DeviceSymbolNotFound);
                symbols = parent.SubSymbols;
            }

            return (IReadOnlyList<AdsSymbolInfo>)symbols
                .Select(s => MapSymbol(s, includeChildren))
                .ToList();
        }, parentPath ?? "<root>", timeout, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<AdsSymbolInfo>> SearchSymbolsAsync(string pattern, bool includeChildren, CancellationToken ct, TimeSpan? timeout = null)
        => RunBrowseAsync(() =>
        {
            var loader = GetSymbolLoader();

            return (IReadOnlyList<AdsSymbolInfo>)FlattenSymbols(loader.Symbols)
                .Where(s => s.InstancePath.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                .Select(s => MapSymbol(s, includeChildren))
                .ToList();
        }, pattern, timeout, ct);

    /// <summary>
    /// Runs a synchronous symbol-browse <paramref name="browse"/> on the thread pool, racing it
    /// against <see cref="PlcTargetOptions.SymbolBrowseTimeoutMs"/> (linked to <paramref name="ct"/>)
    /// so the CALLER stops waiting even though the browse itself cannot be interrupted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The Beckhoff symbol upload inside <paramref name="browse"/> is a blocking call with no
    /// cancellable overload. Passing a <see cref="CancellationToken"/> into an overload of
    /// <c>Task.Run</c> only prevents the delegate from starting at all; once the delegate is
    /// actually running on its thread-pool thread, that token has no further effect — cancelling
    /// it does not make <c>Task.Run</c>'s returned task complete early. So this method does not
    /// rely on that: it races the browse against a separate
    /// <see cref="Task.Delay(int, CancellationToken)"/> via <see cref="Task.WhenAny(Task[])"/>
    /// instead. Whichever finishes first wins:
    /// </para>
    /// <list type="bullet">
    ///   <item><description>
    ///     If the browse wins, its result (or exception, e.g. a "symbol not found"
    ///     <see cref="AdsErrorException"/>) is awaited and returned/propagated normally. The
    ///     now-pointless timer is cancelled immediately rather than left running for up to
    ///     <see cref="PlcTargetOptions.SymbolBrowseTimeoutMs"/> after this method has already
    ///     returned.
    ///   </description></item>
    ///   <item><description>
    ///     If the timer wins — because <paramref name="ct"/> was cancelled or
    ///     <see cref="PlcTargetOptions.SymbolBrowseTimeoutMs"/> elapsed — this method throws
    ///     immediately via <see cref="CancellationDisambiguator"/> and the browse is ABANDONED: it
    ///     keeps running to completion on its thread-pool thread, but its eventual result is
    ///     discarded. The browse itself is never interrupted, only the caller's wait for it. An
    ///     abandoned browse's eventual FAULT (a real possibility: a browse slow enough to blow
    ///     the budget will often go on to fail — ADS upload error, disconnect mid-upload,
    ///     <see cref="GetSymbolLoader"/> faulting) is still observed and logged at Warning via
    ///     <see cref="LogIfAbandonedBrowseFails"/>, rather than left to surface only as an
    ///     unobserved task exception at finalization.
    ///   </description></item>
    /// </list>
    /// </remarks>
    private async Task<IReadOnlyList<AdsSymbolInfo>> RunBrowseAsync(
        Func<IReadOnlyList<AdsSymbolInfo>> browse, string context, TimeSpan? timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var browseTask = Task.Run(browse);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeoutTask = Task.Delay(BrowseTimeoutMsFor(timeout), timeoutCts.Token);

        var winner = await Task.WhenAny(browseTask, timeoutTask).ConfigureAwait(false);

        if (ReferenceEquals(winner, browseTask))
        {
            // The timer is now pointless — cancel it so it doesn't sit alive for up to
            // SymbolBrowseTimeoutMs (30s by default) after this method has already returned.
            timeoutCts.Cancel();
            return await browseTask.ConfigureAwait(false);
        }

        // Abandoned: attach a fire-and-forget continuation so a later fault is observed (never
        // an unobserved task exception) and logged — the caller only ever sees the
        // TimeoutException/OperationCanceledException thrown below, never the browse's own
        // exception, so this is the only place that failure can be diagnosed.
        LogIfAbandonedBrowseFails(browseTask, context);

        throw CancellationDisambiguator.CreateException(ct, context, PlcId, BrowseTimeoutMsFor(timeout));
    }

    /// <summary>
    /// Attaches a fire-and-forget continuation that logs at Warning if the already-abandoned
    /// <paramref name="browseTask"/> later completes with a fault. Accessing
    /// <see cref="Task.Exception"/> inside the continuation marks it observed, so the fault never
    /// surfaces as a <see cref="TaskScheduler.UnobservedTaskException"/> at finalization — which,
    /// on a host configured with <c>ThrowUnobservedTaskExceptions</c>, would crash the process for
    /// something this library cannot control.
    /// </summary>
    private void LogIfAbandonedBrowseFails(Task<IReadOnlyList<AdsSymbolInfo>> browseTask, string context)
    {
        _ = browseTask.ContinueWith(
            t => _logger.LogWarning(
                t.Exception?.GetBaseException(),
                "Abandoned symbol browse for '{Context}' on PLC '{PlcId}' failed after the caller had already stopped waiting for it.",
                context, PlcId),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    /// <summary>
    /// Hard ceiling on how many levels of <see cref="ISymbol.SubSymbols"/> the two symbol-tree
    /// walks below will follow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both walks recurse until <see cref="ISymbol.SubSymbols"/> runs out, which assumes the
    /// symbol tree the ADS client hands back is finite and shallow. That assumption is unverified:
    /// whether Beckhoff self-guards a self-referential type's expansion could not be established
    /// without hardware. This is therefore a cheap guard against a bad failure mode rather than a
    /// fix for a demonstrated bug — and the failure mode is genuinely bad, because it interacts
    /// with the abandon-on-timeout design in <see cref="RunBrowseAsync"/>: a runaway walk is never
    /// interrupted, so it keeps recursing and allocating on a thread-pool thread long after the
    /// caller has been handed its <see cref="TimeoutException"/>, and each retry adds another one.
    /// </para>
    /// <para>
    /// 32 is far beyond any plausible PLC nesting depth (a deeply nested program structure runs to
    /// single digits), so reaching it means something is wrong rather than that a legitimate tree
    /// was truncated. <see cref="ISymbol.IsRecursive"/> — Beckhoff's own flag for a
    /// self-referential type — is the first line of defence; this cap is the backstop for anything
    /// that flag does not catch.
    /// </para>
    /// <para>
    /// Internal rather than private so the guard is directly unit-testable against the cap instead
    /// of against a hard-coded copy of it.
    /// </para>
    /// </remarks>
    internal const int MaxSymbolWalkDepth = 32;

    /// <summary>
    /// Maps a Beckhoff <see cref="ISymbol"/> to the neutral <see cref="AdsSymbolInfo"/> shape,
    /// recursing into <see cref="ISymbol.SubSymbols"/> only when <paramref name="includeChildren"/>
    /// is <see langword="true"/> and there are any — otherwise <see cref="AdsSymbolInfo.Children"/>
    /// is <see langword="null"/>, never an empty list.
    /// </summary>
    /// <remarks>
    /// A symbol flagged <see cref="ISymbol.IsRecursive"/>, or one sitting at
    /// <see cref="MaxSymbolWalkDepth"/>, is mapped as a leaf: its children are not walked and
    /// <see cref="AdsSymbolInfo.Children"/> is <see langword="null"/>, indistinguishable from a
    /// genuine leaf. Truncating rather than throwing keeps a browse useful when one branch of an
    /// otherwise fine tree is pathological.
    /// </remarks>
    private static AdsSymbolInfo MapSymbol(ISymbol symbol, bool includeChildren, int depth = 0)
    {
        List<AdsSymbolInfo>? children = null;
        if (includeChildren && CanDescendInto(symbol, depth))
            children = symbol.SubSymbols.Select(s => MapSymbol(s, includeChildren: true, depth + 1)).ToList();

        return new AdsSymbolInfo(
            symbol.InstancePath,
            symbol.TypeName,
            symbol.Category.ToString(),
            symbol.ByteSize,
            string.IsNullOrEmpty(symbol.Comment) ? null : symbol.Comment,
            children)
        {
            Attributes = MergeAttributes(symbol),
        };
    }

    /// <summary>
    /// Merges a symbol's data-type attributes with its instance attributes, instance winning.
    /// </summary>
    /// <remarks>
    /// TwinCAT declares pragmas in two places, and the OPC UA server semantics distinguish them: a
    /// pragma on a struct or function-block definition releases every instance of that type, while one
    /// on an instance releases only that instance. Reading only <see cref="IAttributedInstance.Attributes"/>
    /// would silently drop every type-level release.
    /// <para>
    /// Takes name/value pairs rather than <c>ITypeAttribute</c> so the merge rule is unit-testable
    /// without constructing a live symbol.
    /// </para>
    /// </remarks>
    internal static IReadOnlyDictionary<string, string> MergeAttributeSources(
        IEnumerable<(string Name, string Value)> typeAttributes,
        IEnumerable<(string Name, string Value)> instanceAttributes)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (name, value) in typeAttributes)
            merged[name] = value;

        foreach (var (name, value) in instanceAttributes)
            merged[name] = value;

        return merged;
    }

    /// <summary>
    /// Collects the merged attribute set for one live symbol.
    /// </summary>
    /// <remarks>
    /// <see cref="IInstance.DataType"/> can be <see langword="null"/> for an unresolved type, in which
    /// case only the instance's own attributes apply. Neither <see cref="ISymbol"/> nor
    /// <see cref="IDataType"/> needs a cast to <see cref="IAttributedInstance"/>: <see cref="ISymbol"/>
    /// already extends it, and <see cref="IDataType"/> declares its own
    /// <see cref="IDataType.Attributes"/> property directly.
    /// </remarks>
    private static IReadOnlyDictionary<string, string> MergeAttributes(ISymbol symbol)
    {
        static IEnumerable<(string, string)> Pairs(ITypeAttributeCollection? attributes)
            => attributes is null
                ? []
                : attributes.Select(a => (a.Name, a.Value));

        return MergeAttributeSources(
            Pairs(symbol.DataType?.Attributes),
            Pairs(symbol.Attributes));
    }

    /// <summary>
    /// Depth-first walk of the entire symbol tree, used by <see cref="SearchSymbolsAsync"/>. Bound
    /// by the same two guards as <see cref="MapSymbol"/>; see <see cref="MaxSymbolWalkDepth"/>.
    /// </summary>
    private static IEnumerable<ISymbol> FlattenSymbols(ISymbolCollection<ISymbol> symbols, int depth = 0)
    {
        foreach (var symbol in symbols)
        {
            yield return symbol;

            if (!CanDescendInto(symbol, depth))
                continue;

            foreach (var child in FlattenSymbols(symbol.SubSymbols, depth + 1))
                yield return child;
        }
    }

    /// <summary>
    /// Whether the symbol-tree walks may follow <paramref name="symbol"/>'s
    /// <see cref="ISymbol.SubSymbols"/> from <paramref name="depth"/> — false when there is nothing
    /// to follow, when Beckhoff has flagged the type self-referential, or when the walk has reached
    /// <see cref="MaxSymbolWalkDepth"/>.
    /// </summary>
    private static bool CanDescendInto(ISymbol symbol, int depth)
        => depth < MaxSymbolWalkDepth
           && !symbol.IsRecursive
           && symbol.SubSymbols.Count > 0;

    /// <summary>
    /// Logs the PLC symbol tree for diagnostics.
    /// Symbols are included when their depth (dot-count in the symbol's <c>InstancePath</c>)
    /// is at most <see cref="SymbolDumpOptions.MaxDepth"/> and, when
    /// <see cref="SymbolDumpOptions.Prefixes"/> is non-empty, the path starts with
    /// at least one configured prefix (case-insensitive).
    /// Filter logic is delegated to <see cref="SymbolDumpFilter.ShouldInclude"/>.
    /// </summary>
    public void LogSymbolTree(SymbolDumpOptions options)
    {
        try
        {
            var settings = new SymbolLoaderSettings(SymbolsLoadMode.DynamicTree);
            var loader = SymbolLoaderFactory.Create(_client, settings);

            // SymbolIterator with recursive search — as recommended in Beckhoff docs.
            var iterator = new SymbolIterator(loader.Symbols, recurse: true);

            _logger.LogInformation("=== PLC symbol tree ({Count} top-level) ===", loader.Symbols.Count);
            foreach (var sym in iterator)
            {
                if (SymbolDumpFilter.ShouldInclude(sym.InstancePath, options))
                {
                    _logger.LogInformation("  {Path} [{Type}, {Size}B]",
                        sym.InstancePath, sym.TypeName, sym.ByteSize);
                }
            }
            _logger.LogInformation("=== End symbol tree ===");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error reading symbol tree");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    private IDynamicSymbolLoader GetSymbolLoader()
    {
        var loader = _symbolLoader;
        if (loader is not null)
            return loader;

        lock (_symbolLoaderLock)
        {
            loader = _symbolLoader;
            if (loader is not null)
                return loader;

            var settings = new SymbolLoaderSettings(SymbolsLoadMode.DynamicTree);
            loader = (IDynamicSymbolLoader)SymbolLoaderFactory.Create(_client, settings);
            _symbolLoader = loader;
            return loader;
        }
    }

    /// <summary>
    /// Test-only seam: overrides the lazily-created symbol loader with a caller-supplied one,
    /// bypassing <see cref="GetSymbolLoader"/>'s <see cref="SymbolLoaderFactory.Create"/> call
    /// (which requires a live, connected <see cref="AdsClient"/>). Internal — reachable only from
    /// <c>Dahlke.TwinCAT.Ads.Tests</c> via <c>InternalsVisibleTo</c>. Production code never calls
    /// this; it exists solely so batch-read partition tests can inject a fake
    /// <see cref="IDynamicSymbolLoader"/> and exercise <see cref="ReadValuesAsync"/>'s container
    /// branch without hardware.
    /// </summary>
    internal void SetSymbolLoaderForTesting(IDynamicSymbolLoader loader) => _symbolLoader = loader;

    // Returns an OperationBound rather than the bare source so `using var cts = ...` CANCELS the
    // token at scope exit — see OperationBound's remarks for why disposal alone leaks an armed
    // timer per call inside Beckhoff's request race.
    private OperationBound CreateTimeoutCts(CancellationToken ct, TimeSpan? timeout)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeoutMsFor(timeout));
        return new OperationBound(cts);
    }

    /// <summary>
    /// The per-operation bound in milliseconds: <paramref name="timeout"/> when a
    /// <see cref="IAdsConnection.WithTimeout"/> scope supplied one, otherwise the target's
    /// configured <see cref="PlcTargetOptions.TimeoutMs"/>.
    /// </summary>
    /// <remarks>
    /// Clamped to <see cref="int.MaxValue"/> rather than left to overflow. A
    /// <see cref="TimeSpan"/> spans far more milliseconds than an <see cref="int"/> can hold, and
    /// the value reaches here straight from a consumer's <c>WithTimeout(...)</c> argument, so
    /// <c>TimeSpan.FromDays(30)</c> is legal input rather than a hypothetical. Negatives cannot
    /// arrive — <see cref="AdsConnectionFacade.WithTimeout"/> rejects them at the boundary — but
    /// the floor of 0 keeps a bad internal caller from reaching
    /// <see cref="CancellationTokenSource.CancelAfter(int)"/>'s own argument exception.
    /// </remarks>
    private int TimeoutMsFor(TimeSpan? timeout) => ToMilliseconds(timeout, _options.TimeoutMs);

    /// <summary>
    /// The browse bound in milliseconds. Same rule as <see cref="TimeoutMsFor"/>, but falling back
    /// to <see cref="PlcTargetOptions.SymbolBrowseTimeoutMs"/> — a scope's timeout deliberately
    /// replaces the browse bound too, so one <c>WithTimeout</c> covers every operation the scoped
    /// connection performs rather than silently exempting the slowest one.
    /// </summary>
    private int BrowseTimeoutMsFor(TimeSpan? timeout) => ToMilliseconds(timeout, _options.SymbolBrowseTimeoutMs);

    private static int ToMilliseconds(TimeSpan? timeout, int fallbackMs)
    {
        if (timeout is not { } value) return fallbackMs;
        var ms = (long)value.TotalMilliseconds;
        return ms < 0 ? 0 : ms > int.MaxValue ? int.MaxValue : (int)ms;
    }

    private sealed class NotificationSubscription(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
