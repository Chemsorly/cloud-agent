-- Data that comes from an agent is "json", not "jsonb": it is kept exactly as it came, and jsonb refuses some valid texts
-- (for example a zero character in the output of a command).

create table sessions (
    id            uuid primary key,
    owner         text not null,
    agent         text not null,
    name          text,
    name_chosen   boolean not null default false, -- by a person, so the agent's names don't count
    model         text,
    effort        text,
    machine       json not null,
    has_started   boolean not null default false,
    restart       text,                         -- null, AfterTurn, Now: the pod is replaced by one with the new machine
    deleted_at    timestamptz,                  -- pod and drive are being removed, the row goes last
    awake         boolean not null,
    woken_at      timestamptz default now(),    -- null: a runner has started since then
    created_at    timestamptz not null default now(),
    last_activity timestamptz not null default now(),
    last_seq      bigint not null default 0,
    seen_seq      bigint not null default 0,
    seen_at       timestamptz,
    last_turn     int not null default 0,
    open_turn     int,                          -- null: no turn is running
    turn_since    timestamptz,                  -- when the open turn began
    last_end      text,                         -- how the last turn ended
    last_line     text,                         -- for the list of sessions
    open_askings  text[] not null default '{}', -- ids of questions without an answer
    runner_start  uuid,                         -- null: no runner has started since the session woke up
    runner_batch  bigint not null default 0,    -- last batch of this start
    runner_url    text,                         -- where the runner listens, as the Controller sees it; null: not ready
    pod_state     text not null default 'None',
    pod_problem   text,                         -- why the pod can't start
    pod_detail    text,
    drive_used    int,                          -- in percent
    memory_out_at timestamptz                   -- when the pod last used too much memory
);
create index on sessions (owner, last_activity desc);

-- The chat log.
create table events (
    session uuid not null references sessions on delete cascade,
    seq     bigint not null,
    time    timestamptz not null,
    turn    int,
    type    text not null,
    data    json not null,
    primary key (session, seq)
);

-- What is in progress right now.
create table drafts (
    session uuid primary key references sessions on delete cascade,
    items   json not null
);

-- What waits for the runner. Rows stay, so a prompt that is sent again is recognised.
create table inbox (
    id        bigint generated always as identity primary key,
    session   uuid not null references sessions on delete cascade,
    kind      text not null,
    state     text not null default 'waiting', -- waiting, done, withdrawn
    prompt_id uuid,
    item      json not null,
    unique (session, prompt_id)
);
create index on inbox (session, id) where state = 'waiting';

-- What people attach to a prompt. Without a session until the prompt is sent.
create table files (
    id         uuid primary key,
    owner      text not null,
    session    uuid references sessions on delete cascade,
    name       text not null,
    media_type text not null,
    size       bigint not null,
    content    bytea not null,
    created_at timestamptz not null default now()
);
alter table files alter column content set storage external; -- most files are compressed already
create index on files (session);
create index on files (created_at) where session is null;

-- Instructions, MCP servers and variables of a person. Values in it are encrypted.
create table settings (
    owner text primary key,
    value json not null
);

-- What an agent reports about its login.
create table logins (
    owner      text not null,
    agent      text not null,
    account    jsonb not null,
    updated_at timestamptz not null,
    limits_at  timestamptz,
    primary key (owner, agent)
);
