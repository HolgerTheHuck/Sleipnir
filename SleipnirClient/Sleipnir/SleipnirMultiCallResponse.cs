using System.Text.Json;

namespace SleipnirClient.Sleipnir
{
    public class SleipnirMultiCallResponse
    {
        // Einmalige, wiederverwendete Options statt pro Instanz (D3).
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public ExecutionMode Mode { get; set; } = ExecutionMode.Serial;

        public List<SleipnirResponse?>? Responses { get; set; }

        public static async Task<SleipnirMultiCallResponse> Call(ISleipnirClient client, SleipnirMultiRequest request)
        {
            var response = await client.Call(request);
            return new SleipnirMultiCallResponse()
            {
                Responses = response?.ToList()
            };
        }

        /// <summary>
        /// Liefert das Ergebnis des per <paramref name="name"/> (Request-Id) benannten
        /// Sub-Calls deserialisiert in <typeparamref name="T"/>. Liefert <c>default</c>
        /// bei nicht-erfolgreichem Sub-Call oder fehlendem <c>Data</c>; siehe
        /// <see cref="GetError"/> für die Fehlerdetails.
        /// Achtung: Der Name ist die Request-Id — zwei Member mit derselben Id (zwei Calls
        /// desselben Methods ohne <c>.Named(...)</c>) sind am Namen nicht unterscheidbar;
        /// <see cref="Get{T}(string)"/> liefert dann den ersten Treffer. Für diesen Fall
        /// <see cref="GetAt{T}(int)"/> verwenden.
        /// </summary>
        public T? Get<T>(string name)
        {
            var theResult = Responses?.FirstOrDefault(s => s?.Id == name);
            if (theResult is not { IsSuccess: true })
                return default;

            // Single-Pass Fast-Path: DataBytes direkt in T (kein JsonElement-Baum),
            // Fallback über Data wie in SleipnirClientBase.Call<T>.
            if (theResult.DataBytes is { } dataBytes && dataBytes.Length > 0)
                return JsonSerializer.Deserialize<T>(dataBytes, JsonOptions);

            if (!theResult.Data.HasValue)
                return default;

            return theResult.Data.Value.Deserialize<T>(JsonOptions);
        }

        /// <summary>
        /// Liefert das Ergebnis des Sub-Calls an der Position <paramref name="index"/> (0-basiert,
        /// Reihenfolge der Requests) deserialisiert in <typeparamref name="T"/> — eindeutig auch
        /// für zwei Member mit derselben Request-Id (zwei Calls desselben Methods ohne
        /// <c>.Named(...)</c>). Der Server hält die Response-Reihenfolge der Requests in allen
        /// Ausführungsmodi ein (Parallel via Task.WhenAll, Serial sequenziell, topologische Batches
        /// in Kahn-Ordnung). Liefert <c>default</c> bei außerhalb des Bereichs, nicht-erfolgreichem
        /// Sub-Call oder fehlendem <c>Data</c>; siehe <see cref="GetErrorAt"/> für die Fehlerdetails.
        /// </summary>
        public T? GetAt<T>(int index)
        {
            var theResult = Responses is { Count: > 0 } list && index >= 0 && index < list.Count
                ? list[index]
                : null;
            if (theResult is not { IsSuccess: true })
                return default;

            if (theResult.DataBytes is { } dataBytes && dataBytes.Length > 0)
                return JsonSerializer.Deserialize<T>(dataBytes, JsonOptions);

            if (!theResult.Data.HasValue)
                return default;

            return theResult.Data.Value.Deserialize<T>(JsonOptions);
        }

        /// <summary>
        /// Liefert die strukturierten Fehlerdetails des per <paramref name="name"/>
        /// benannten Sub-Calls oder <c>null</c>, wenn der Sub-Call erfolgreich war
        /// oder nicht gefunden wurde. Bei zwei Membern mit derselben Id liefert sie die Fehlerdetails
        /// des ersten Treffers — siehe <see cref="GetAt{T}(int)"/> für den eindeutigen Positionsgriff.
        /// </summary>
        public SleipnirError? GetError(string name)
        {
            var theResult = Responses?.FirstOrDefault(s => s?.Id == name);
            if (theResult is null or { IsSuccess: true })
                return null;

            return theResult.Error ?? SleipnirError.FromResponse(theResult);
        }

        /// <summary>
        /// Liefert die strukturierten Fehlerdetails des Sub-Calls an der Position
        /// <paramref name="index"/> (0-basiert, Reihenfolge der Requests) oder <c>null</c>,
        /// wenn der Sub-Call erfolgreich war oder außerhalb des Bereichs lag.
        /// </summary>
        public SleipnirError? GetErrorAt(int index)
        {
            var theResult = Responses is { Count: > 0 } list && index >= 0 && index < list.Count
                ? list[index]
                : null;
            if (theResult is null or { IsSuccess: true })
                return null;

            return theResult.Error ?? SleipnirError.FromResponse(theResult);
        }
    }
}