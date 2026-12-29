# Deployment

One Linux server runs everything with Docker Compose: a Caddy proxy with automatic HTTPS, the web app, and SQL Server.

## What you need

- An **x86-64** server with at least 4 GB of memory, 20 GB of disk, and Docker with the Compose plugin. SQL Server has no ARM image.
- A domain name whose DNS record points at the server.
- Ports 80 and 443 open to the internet. Nothing else needs to be: the database is not published.

## First deployment

Get the code onto the server, then create the settings file:

```bash
cp .env.example .env && chmod 600 .env
```

Fill in `DOMAIN`, the two database passwords, and the administrator's details. The file explains each value. Then start it:

```bash
docker compose up -d --build
```

On the first start the database, its tables and the administrator account are created. Check that every service is healthy (`db-init` exits when it is done):

```bash
docker compose ps -a
```

Open `https://<your domain>` and sign in with `ADMIN_PHONE` and `ADMIN_PASSWORD`. Then change the password under your name, top right. `ADMIN_PASSWORD` is only read while the database has no administrator, so it has no effect afterwards.

## Showcase or real clinic

`DEMO_DATA=true` fills an empty database with sample doctors, patients and about a month of appointments. Everyone in it shares `DEMO_USER_PASSWORD`, so use it only for a showcase. Sample data cannot be removed again; start a real clinic with an empty database.

Before putting real patient records in, read the known limitations in the [README](../README.md#known-limitations-and-what-is-next). In particular, check the limits of the audit log and how long your health-data rules require you to keep it.

## Email and text messages

They are off by default. Fill in the `SMTP_` settings, the `TWILIO_` settings, or both, set `NOTIFICATIONS_ENABLED=true`, and run `docker compose up -d` again. Gmail needs an app password, not the account password.

## Updating

Take a backup first. The app applies new migrations when it starts.

```bash
git pull && docker compose up -d --build
```

## Backups

The data lives in the `clinix_db-data` volume. This writes a backup inside it:

```bash
docker compose exec db sh -c 'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost -U sa -Q "BACKUP DATABASE ClinixDb TO DISK = N'\''/var/opt/mssql/data/clinix.bak'\'' WITH INIT, CHECKSUM"'
```

Copy it off the server, and run both from a daily cron job:

```bash
docker compose cp db:/var/opt/mssql/data/clinix.bak ./clinix.bak
```

To restore, copy the file back with `docker compose cp ./clinix.bak db:/var/opt/mssql/data/`, stop the app, and run this. It **replaces everything** in the database:

```bash
docker compose exec -u root db chown mssql /var/opt/mssql/data/clinix.bak
```

```bash
docker compose exec db sh -c 'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -C -b -S localhost -U sa -Q "RESTORE DATABASE ClinixDb FROM DISK = N'\''/var/opt/mssql/data/clinix.bak'\'' WITH REPLACE"'
```

```bash
docker compose up -d
```

## Operations

- **Logs** are JSON on standard output: `docker compose logs -f app`.
- **Health:** `/health/live` says the process is up, `/health/ready` also checks the database. Point an uptime monitor at the second.
- **Failed messages** stay in the `OutboxMessages` table with `DeadLetteredAtUtc` and `LastError` set.
- **Lost administrator password:** another administrator can reset it from the user's page. Keep at least two.
- **Changing database passwords:** `APP_DB_PASSWORD` can be changed in `.env` followed by `docker compose up -d`. `DB_SA_PASSWORD` must also be changed inside SQL Server first, with `ALTER LOGIN sa WITH PASSWORD = '...'`.

## Hosting it elsewhere

The image runs on any container host. It listens on port 8080 and needs an SQL Server or Azure SQL connection string in `ConnectionStrings__ClinixConnection`. The host must terminate HTTPS, support WebSockets, keep the app running without scaling to zero (background workers send the messages), and run a single instance or use sticky sessions. Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` only if the container cannot be reached except through the host's proxy.
