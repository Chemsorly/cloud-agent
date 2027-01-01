-- The MCP servers a session gets, by their ids in the settings. Null for all: so it was before they could be chosen.
alter table sessions add column servers uuid[];
