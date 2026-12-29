-- Safe to run on every start. APP_DB_PASSWORD comes from the environment.
IF DB_ID('ClinixDb') IS NULL CREATE DATABASE ClinixDb;
GO
IF SUSER_ID('clinix_app') IS NULL
    CREATE LOGIN clinix_app WITH PASSWORD = '$(APP_DB_PASSWORD)', DEFAULT_DATABASE = ClinixDb;
ELSE
    ALTER LOGIN clinix_app WITH PASSWORD = '$(APP_DB_PASSWORD)';
GO
USE ClinixDb;
GO
IF USER_ID('clinix_app') IS NULL CREATE USER clinix_app FOR LOGIN clinix_app;
-- After restoring a backup from another server, the user has to be tied to this server's login.
ELSE ALTER USER clinix_app WITH LOGIN = clinix_app;
-- Owner of this one database, because the app applies its own migrations.
ALTER ROLE db_owner ADD MEMBER clinix_app;
GO
