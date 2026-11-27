-- Device/peer-local replay state: deliberately excluded from Library snapshots.
-- operation_id uniqueness is stronger than (operation_id, fingerprint) uniqueness:
-- neither an identical replay nor a conflicting fingerprint can commit another receipt.
create table peer_import_receipts (
    operation_id text primary key not null,
    library_id text not null,
    fingerprint text not null,
    created_utc_ms integer not null,
    payload_json text not null
);
create index idx_peer_import_receipts_created on peer_import_receipts(created_utc_ms);
