START TRANSACTION;
ALTER TABLE "Users" ADD "Username" character varying(40);

UPDATE "Users" SET "Username" = 'user_' || replace(lower("Id"::text), '-', '') WHERE "Username" IS NULL;

ALTER TABLE "Users" ALTER COLUMN "Username" TYPE character varying(40);
ALTER TABLE "Users" ALTER COLUMN "Username" SET NOT NULL;

CREATE UNIQUE INDEX "IX_Users_Username" ON "Users" ("Username");

ALTER TABLE "Users" ADD CONSTRAINT "CK_Users_Username_Normalized" CHECK ("Username" = lower("Username") AND "Username" ~ '^[a-z0-9][a-z0-9_]{1,38}[a-z0-9]$');

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261214120000_AddUsernames', '11.0.0');

COMMIT;

