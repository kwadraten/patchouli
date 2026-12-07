-- Peer-local replay epoch. Never published as Library snapshot data.
create table peer_import_state (
    singleton integer primary key check(singleton = 1),
    restore_cutoff_utc_ms integer not null
);
insert into peer_import_state(singleton, restore_cutoff_utc_ms) values(1, 0);
