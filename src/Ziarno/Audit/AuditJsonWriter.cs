using System.Text.Json;

namespace Ziarno.Audit;

/// <summary>
/// Writes audit events. Callers use the English names of schema 2. When schema 1 is selected (<see cref="AiAuditSchema"/>), the writer
/// replaces field names and constant values with the Polish ones, so existing journals keep their format.
/// This type holds the whole mapping between the two schemas.
/// </summary>
/// <remarks>
/// Several English names can share one Polish name, but one English name always has one Polish name. Where a Polish name has two
/// meanings, the English names differ. A name without an entry below is the same in both schemas.
/// </remarks>
internal sealed class AuditJsonWriter(Utf8JsonWriter json)
{
    // Read once per event, so a change in the meantime cannot mix the schemas.
    private readonly bool _legacy = AiAuditSchema.Version == 1;

    internal int SchemaVersion => _legacy ? 1 : 2;

    /// <summary>Returns a constant from the library's code in the active schema. Do not pass values that come from data.</summary>
    internal static string Constant(string value) => AiAuditSchema.Version == 1 ? LegacyConstant(value) : value;

    /// <summary>Writes a constant from the library's code. Values that come from data go through <c>WriteString</c>, unchanged.</summary>
    internal void WriteConstant(string name, string value) => json.WriteString(Name(name), _legacy ? LegacyConstant(value) : value);

    internal void WriteString(string name, string? value) => json.WriteString(Name(name), value);
    internal void WriteString(string name, Guid value) => json.WriteString(Name(name), value);
    internal void WriteString(string name, DateTimeOffset value) => json.WriteString(Name(name), value);
    internal void WriteNumber(string name, long value) => json.WriteNumber(Name(name), value);
    internal void WriteNumber(string name, double value) => json.WriteNumber(Name(name), value);
    internal void WriteNumber(string name, decimal value) => json.WriteNumber(Name(name), value);
    internal void WriteBoolean(string name, bool value) => json.WriteBoolean(Name(name), value);
    internal void WriteStringValue(string value) => json.WriteStringValue(value);
    internal void WriteStartObject() => json.WriteStartObject();
    internal void WriteStartObject(string name) => json.WriteStartObject(Name(name));
    internal void WriteEndObject() => json.WriteEndObject();
    internal void WriteStartArray(string name) => json.WriteStartArray(Name(name));
    internal void WriteEndArray() => json.WriteEndArray();

    private string Name(string name) => _legacy ? LegacyName(name) : name;

    private static string LegacyName(string name) => name switch
    {
        // Envelope
        "schema_version" => "wersja_schematu",
        "time" => "czas",
        "type" => "typ",
        "tenant" => "spolka",
        "user" => "uzytkownik",
        "scope" => "postepowanie",
        "run" => "uruchomienie",
        "role" => "rola",
        "address" => "adres",
        "object" => "obiekt",
        "correlation" => "korelacja",

        // Shared by many events
        "outcome" or "result" => "wynik",
        "code" => "kod",
        "operation" => "operacja",
        "task" => "zadanie",
        "action" => "dzialanie",
        "filter" => "filtr",
        "rule" => "regula",
        "phase" => "etap",
        "threshold" => "prog",
        "tool" => "narzedzie",
        "page" => "strona",
        "document" => "dokument",
        "version" or "model_revision" => "wersja",
        "run_version" => "wersja_przebiegu",
        "call_event_id" => "id_zdarzenia_wywolania",
        "call_id" or "attempt_id" => "id_wywolania",
        "approval_id" or "consent_id" => "id_zgody",
        "content_hash" or "document_hash" => "skrot_tresci",
        "prefix_hash" => "skrot_prefiksu",

        // Model calls and budgets
        "provider" => "dostawca",
        "provider_model" => "model_dostawcy",
        "data_class" => "klasa_danych",
        "input_tokens" => "tokeny_wejscie",
        "output_tokens" => "tokeny_wyjscie",
        "token_source" => "pochodzenie_tokenow",
        "duration_ms" => "czas_ms",
        "http_attempts" => "proby_http",
        "cost" => "koszt",
        "spent" => "wydano",
        "currency" => "waluta",
        "after_gateway_denial" => "po_odmowie_bramki",
        "attempts" => "proby",
        "client_attempt_id" => "id_klienta",
        "gateway_call_id" => "id_bramki",
        "deployment" => "wdrozenie",
        "http_status" => "http",
        "outcome_unknown" => "wynik_nieznany",
        "published_sources" => "zrodla_publikowane",
        "indexed_revision" => "rewizja",
        "protocol" => "protokol",

        // Agent runs, tools and actions
        "request_ref" => "polecenie_ref",
        "steps" or "steps_completed" => "kroki",
        "number" => "numer",
        "kind" => "krok",
        "performed_by" => "wykonuje",
        "tools" => "narzedzia",
        "name" => "nazwa",
        "sources" => "zrodla",
        "filters" => "filtry",
        "execution_id" => "id_wykonania",
        "write_tool" => "narzedzie_zapisu",
        "tool_journal" => "dziennik_narzedzia",
        "policy_version" => "wersja_reguly",
        "action_hash" => "skrot_zadania",
        "approvers" => "zatwierdzajacy",

        // Anomalies, documents and switches
        "count" => "licznik",
        "samples" => "mianownik",
        "window_start" => "okno_od",
        "window_end" => "okno_do",
        "location" => "polozenie",
        "fragment_count" => "liczba_fragmentow",
        "settings_revision" => "rewizja_ustawien",
        "rule_scope" => "zakres_reguly",
        "module" => "modul",
        "function" => "funkcja",
        "team" => "zespol",
        "category" => "kategoria",
        "permit_id" => "id_dopuszczenia",
        "admitted_at" => "czas_dopuszczenia",
        "permit_roles" => "role_dopuszczenia",
        _ => name,
    };

    private static string LegacyConstant(string value) => value switch
    {
        // Outcomes
        "success" => "sukces",
        "error" => "błąd",
        "warning" => "ostrzeżenie",
        "denied" => "odmowa",
        "flagged" => "oznaczono",
        "content_blocked" => "blokada treści",
        "approved" => "zatwierdzono",
        "rejected" => "odrzucono",
        "recorded" => "zapisano",
        "allowed" => "dopuszczono",
        "reconciled" => "uzgodniono",
        "denied_before_call" => "odmowa przed wywołaniem",
        "call_completed" => "wywołanie zakończone",
        "failed_after_start" => "błąd po rozpoczęciu wywołania",
        "not_checked" => "brak sprawdzenia",
        "detected" => "wykryto",
        "threshold_exceeded" => "przekroczono próg",
        "fragment_excluded" => "fragment wyłączony",
        "enabled" => "włączono",
        "disabled" => "wyłączono",
        "released" => "zwolniono",

        // Actions and the performer of an agent step
        "automatic_execution" => "automatyczne wykonanie",
        "approved_execution" => "wykonanie zatwierdzone",
        "effect_lookup" => "odczyt skutku",
        "code" => "kod",

        // Operations of action authorization
        "ai-approval" => "zatwierdzanie-ai",
        "ai-queueing" => "kolejkowanie-ai",
        "ai-execution" => "wykonanie-ai",
        "ai-reconciliation" => "uzgodnienie-ai",
        "content-review" => "kontrola-tresci",

        // Findings of the confidentiality review
        "content" => "treść",
        "recipient" => "adresat",
        "attachment-name:" => "nazwa załącznika:",
        "attachment:" => "załącznik:",
        "attachment-extraction" => "odczyt-załącznika",
        "incomplete_extraction" => "niepełny_odczyt",
        "incomplete extraction" => "niepełny odczyt",
        _ => value,
    };
}
