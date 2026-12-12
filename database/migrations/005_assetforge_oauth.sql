begin;

alter table auth_requests add column if not exists app_state varchar(43);
alter table auth_requests add column if not exists app_challenge varchar(43);
alter table auth_login_tickets add column if not exists app_state varchar(43);
alter table auth_login_tickets add column if not exists app_challenge varchar(43);

-- Separate credential association: provider email can never select or reassign a user.
create table if not exists auth_assetforge_identities (
    provider varchar(30) not null check (provider in ('google', 'microsoft')),
    provider_subject varchar(320) not null,
    user_id uuid not null references auth_users(id) on delete cascade unique,
    provider_email varchar(320),
    primary key (provider, provider_subject)
);

commit;
