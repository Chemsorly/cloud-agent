-- The files of one or more sessions, on a drive that has the same id. It is the id of the session it was made for, which may be gone by now.
create table storages (
    id         uuid primary key,
    owner      text not null,
    name       text,                            -- null: the one of its oldest session
    size_gi    int not null,                    -- counts instead of the one in sessions.machine, for all its sessions
    root       boolean not null default false,  -- the same
    shared     boolean not null default false,  -- several sessions may have a pod at the same time. Fixed: a drive can't learn it later
    used       int,                             -- in percent
    holder     uuid not null,                   -- the one session that may have a pod, unless it is shared
    created_at timestamptz not null default now(),
    deleted_at timestamptz                      -- the drive is being removed, the row goes last
);
create index on storages (owner);

-- Until now each session had its own. Of sessions.drive_used nothing is read any more.
insert into storages (id, owner, size_gi, root, used, holder, created_at, deleted_at)
select id, owner, (machine->>'driveGi')::int, (machine->>'root')::boolean, drive_used, id, created_at, deleted_at from sessions;
alter table sessions add column storage uuid references storages;
update sessions set storage = id;
alter table sessions alter column storage set not null;
create index on sessions (storage);
