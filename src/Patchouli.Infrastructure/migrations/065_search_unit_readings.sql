-- Pre-PIM units have no readings. Project them when building new units, not during FTS rebuilds.
alter table search_units add column reading_text text;
