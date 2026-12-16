-- Одноразовая база синтетического стенда. Этот файл не продуктовая миграция.
\getenv app_password MIGO_STAND_APP_PASSWORD
CREATE ROLE migo_owner NOLOGIN;
CREATE ROLE migo_migrator NOLOGIN NOINHERIT;
GRANT migo_owner TO migo_migrator WITH INHERIT FALSE, SET TRUE, ADMIN FALSE;
CREATE ROLE migo_api LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS
    PASSWORD :'app_password';
\unset app_password
CREATE DATABASE migo_stand OWNER migo_owner;
REVOKE ALL ON DATABASE migo_stand FROM PUBLIC;
REVOKE ALL ON DATABASE postgres, template1 FROM PUBLIC;
GRANT CONNECT ON DATABASE migo_stand TO migo_api;
\connect migo_stand
REVOKE ALL ON SCHEMA public FROM PUBLIC;
ALTER DEFAULT PRIVILEGES FOR ROLE migo_owner REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;
