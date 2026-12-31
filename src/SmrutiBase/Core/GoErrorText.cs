using System.Collections.Frozen;

namespace SmrutiBase;

/// <summary>
/// The text of a Go validation error as PocketBase's code wrote it. Answers carry each message as a sentence
/// (PocketBase's <c>inflector.Sentenize</c>: a capital letter and a final period), but Go's error text keeps the
/// message as written: on the command line (a failed migration, the superuser commands), where ozzo-validation's
/// <c>Errors.Error()</c> joins them as "key: message; key: message." with nested errors in parentheses, and in the
/// request log's details. SmrutiBase keeps the answer's sentence in <see cref="FieldError.Message"/>, so each of
/// PocketBase's codes says how to get back to the original: ozzo-validation's own messages are lowercase without a
/// period ("cannot be blank"), and PocketBase's are capitalised, with a final period ("Collection name must be unique
/// (case insensitive).") or without ("Value must be unique"). The tables come from every <c>validation.NewError</c> in
/// PocketBase v0.40.6 and pocketbase/ozzo-validation; where one code has both forms (the password field writes its
/// length and format errors without the period the text field has), the error carries its exact text in
/// <see cref="FieldError.GoText"/>. Any other code is a program's own, and its message is the text it was given.
/// Probed against the pinned binary: failing migrations (<c>tests/migrations</c>) and the request log
/// (<c>tests/probe/request-log-probe.mjs</c>).
/// </summary>
internal static class GoErrorText
{
    /// <summary>Go's text for an exception: validation errors as ozzo-validation writes them, otherwise the message.</summary>
    public static string Of(Exception ex) => ex switch
    {
        ValidationException { Tree: { } tree } => tree.ToString(),
        ValidationException invalid => Join(invalid.Errors),
        AfterTransactionException late => late.Message,
        AggregateException all => string.Join("\n", all.InnerExceptions.Select(Of)),
        ScriptException script => script.GoText,
        _ => ex.Message,
    };

    /// <summary>ozzo-validation's Errors.Error() for flat errors: "key: message; key: message." with the keys sorted.</summary>
    public static string Join(IReadOnlyDictionary<string, FieldError> errors) => errors.Count == 0 ? "" :
        string.Join("; ", errors.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => e.Key + ": " + Raw(e.Value))) + ".";

    /// <summary>A validation message as the Go code wrote it, from the sentence an answer carries.</summary>
    public static string Raw(FieldError e)
    {
        if (e.GoText is { } exact) return exact;
        if (e.Render is not null) return e.Text; // a script's own
        var m = e.Message;
        if (WithPeriod.Contains(e.Code)) return m;
        var lower = Lowercase.Contains(e.Code);
        if (!lower && !WithoutPeriod.Contains(e.Code)) return m; // a program's own code: its text as given
        if (m.EndsWith('.')) m = m[..^1];
        if (lower && m.Length > 0) m = char.ToLowerInvariant(m[0]) + m[1..];
        return m;
    }

    private static readonly FrozenSet<string> Lowercase = new[]
    {
        "validation_date_invalid",
        "validation_date_out_of_range",
        "validation_empty",
        "validation_in_invalid",
        "validation_invalid_autogenerate_pattern",
        "validation_invalid_cron",
        "validation_invalid_regex",
        "validation_invlaid_ip_or_subnet",
        "validation_is_alpha",
        "validation_is_alphanumeric",
        "validation_is_ascii",
        "validation_is_base64",
        "validation_is_country_code_2_letter",
        "validation_is_country_code_3_letter",
        "validation_is_credit_card",
        "validation_is_currency_code",
        "validation_is_data_uri",
        "validation_is_dial_string",
        "validation_is_digit",
        "validation_is_dns_name",
        "validation_is_domain",
        "validation_is_e164_number",
        "validation_is_email",
        "validation_is_float",
        "validation_is_full_width",
        "validation_is_half_width",
        "validation_is_hex_color",
        "validation_is_hexadecimal",
        "validation_is_host",
        "validation_is_int",
        "validation_is_ip",
        "validation_is_ipv4",
        "validation_is_ipv6",
        "validation_is_isbn",
        "validation_is_isbn_10",
        "validation_is_isbn_13",
        "validation_is_json",
        "validation_is_latitude",
        "validation_is_longitude",
        "validation_is_lower_case",
        "validation_is_mac_address",
        "validation_is_mongo_id",
        "validation_is_multibyte",
        "validation_is_port",
        "validation_is_printable_ascii",
        "validation_is_request_url",
        "validation_is_rgb_color",
        "validation_is_semver",
        "validation_is_ssn",
        "validation_is_sub_domain",
        "validation_is_upper_case",
        "validation_is_url",
        "validation_is_utf_digit",
        "validation_is_utf_letter",
        "validation_is_utf_numeric",
        "validation_is_uuid",
        "validation_is_uuid_v3",
        "validation_is_uuid_v4",
        "validation_is_uuid_v5",
        "validation_is_variable_width",
        "validation_key_missing",
        "validation_key_unexpected",
        "validation_key_wrong_type",
        "validation_length_empty_required",
        "validation_length_invalid",
        "validation_length_out_of_range",
        "validation_length_too_long",
        "validation_length_too_short",
        "validation_match_invalid",
        "validation_max_less_equal_than_required",
        "validation_max_less_than_required",
        "validation_min_greater_equal_than_required",
        "validation_min_greater_than_required",
        "validation_multiple_of_invalid",
        "validation_nil",
        "validation_nil_or_not_empty_required",
        "validation_not_in_invalid",
        "validation_not_nil_required",
        "validation_request_is_request_uri",
        "validation_required",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> WithPeriod = new[]
    {
        "validation_backup_name_exists",
        "validation_collection_name_exists",
        "validation_collection_name_id_duplicate",
        "validation_collection_name_invalid",
        "validation_collection_system_flag_change",
        "validation_collection_system_name_change",
        "validation_collection_system_rule_change",
        "validation_collection_type_change",
        "validation_conflicting_rate_limit_rule",
        "validation_duplicated_index_definition",
        "validation_duplicated_index_name",
        "validation_duplicated_provider",
        "validation_existing_index_name",
        "validation_field_relation_change",
        "validation_field_relation_missing_collection",
        "validation_field_type_change",
        "validation_file_size_limit",
        "validation_forbidden_pk_character",
        "validation_found_via",
        "validation_indexes_not_supported",
        "validation_invalid_auth_collection",
        "validation_invalid_auth_id",
        "validation_invalid_collection",
        "validation_invalid_collection_id",
        "validation_invalid_collection_type",
        "validation_invalid_field_value",
        "validation_invalid_file",
        "validation_invalid_format",
        "validation_invalid_index_expression",
        "validation_invalid_latitude",
        "validation_invalid_longitude",
        "validation_invalid_mime_type",
        "validation_invalid_new_email",
        "validation_invalid_old_password",
        "validation_invalid_or_existing_id",
        "validation_invalid_password",
        "validation_invalid_provider",
        "validation_invalid_record",
        "validation_invalid_token",
        "validation_invalid_token_claims",
        "validation_invalid_token_email",
        "validation_invalid_token_payload",
        "validation_invalid_unique_system_field_index",
        "validation_max_text_constraint",
        "validation_mfa_not_enough_auths",
        "validation_min_text_constraint",
        "validation_missing_email_field",
        "validation_missing_password_field",
        "validation_missing_primary_key",
        "validation_missing_provider",
        "validation_missing_required_unique_index",
        "validation_missing_unique_constraint",
        "validation_missing_verified_field",
        "validation_must_be_system",
        "validation_must_be_system_and_hidden",
        "validation_pk_change",
        "validation_pk_invalid",
        "validation_relation_field_non_view_base_collection",
        "validation_reserved_field_name",
        "validation_reserved_pk",
        "validation_system_field_change",
        "validation_token_collection_mismatch",
        "validation_token_email_mismatch",
        "validation_unknown_field",
        "validation_unsupported_composite_pk",
        "validation_unsupported_value_type",
        "validation_values_mismatch",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> WithoutPeriod = new[]
    {
        "validation_collections_import_failure",
        "validation_content_size_limit",
        "validation_duplicated_field_id",
        "validation_duplicated_field_name",
        "validation_email_domain_not_allowed",
        "validation_invalid_autogenerate_pattern_value",
        "validation_invalid_json",
        "validation_invalid_rule",
        "validation_invalid_url",
        "validation_invalid_value",
        "validation_invalid_view_query",
        "validation_json_size_limit",
        "validation_max_number_constraint",
        "validation_min_number_constraint",
        "validation_missing_field",
        "validation_missing_rel_collection",
        "validation_missing_rel_records",
        "validation_not_a_number",
        "validation_not_enough_values",
        "validation_not_unique",
        "validation_only_int_constraint",
        "validation_too_many_files",
        "validation_too_many_values",
        "validation_url_domain_not_allowed",
    }.ToFrozenSet(StringComparer.Ordinal);
}
