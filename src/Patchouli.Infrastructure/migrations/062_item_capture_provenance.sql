-- Web capture provenance (issue #59): source fields that have no Patchouli column, the
-- source citation key and the client's opaque session keys, kept per item as audit data.
-- It is Library data (synchronized with the item), never CSL variables.
create table if not exists item_capture_provenance (
    item_id text primary key not null,
    source text not null,
    source_uri text null,
    payload_json text not null,
    created_at text not null,
    foreign key (item_id) references items(item_id) on delete cascade,
    check (length(trim(source)) > 0),
    check (json_valid(payload_json))
);

-- Capture duplicate candidates probe exact (scheme, value) pairs. The existing unique index
-- leads with item_id and cannot serve that lookup; values compare case-insensitively (DOI).
create index if not exists idx_item_identifiers_scheme_value
    on item_identifiers(scheme, value collate nocase);
