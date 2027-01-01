-- A login of somebody's own for an agent, with what the agent reports about it. Without an owner it is the login of the installation: that one
-- is in a Kubernetes secret, so only the reports about it are here.
alter table logins
    add column id     uuid,        -- a new one for every login, so a report about the one before doesn't count
    add column kind   text,
    add column value  text,        -- encrypted
    add column set_at timestamptz,
    alter column account drop not null,
    alter column updated_at drop not null;

-- Until now everybody used the one of the installation, and had a row about it. The newest one is right.
delete from logins old using logins newer
where newer.agent = old.agent and (newer.updated_at, newer.owner) > (old.updated_at, old.owner);
update logins set owner = '';

-- The own login the last pod was started with. Null for the one of the installation.
alter table sessions add column login uuid;
