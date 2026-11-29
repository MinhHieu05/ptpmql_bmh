BEGIN TRANSACTION;
CREATE TABLE "RoleActionPermissions" (
    "RoleId" TEXT NOT NULL,
    "Area" TEXT NOT NULL,
    "Controller" TEXT NOT NULL,
    "Action" TEXT NOT NULL,
    "IsAllowed" INTEGER NOT NULL,
    CONSTRAINT "PK_RoleActionPermissions" PRIMARY KEY ("RoleId", "Area", "Controller", "Action"),
    CONSTRAINT "FK_RoleActionPermissions_AspNetRoles_RoleId" FOREIGN KEY ("RoleId") REFERENCES "AspNetRoles" ("Id") ON DELETE CASCADE
);

INSERT INTO "__IdentityMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261126070530_DynamicRoleActionPermissions', '10.0.12');

COMMIT;

