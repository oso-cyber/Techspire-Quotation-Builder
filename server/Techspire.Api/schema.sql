USE [TechspireQuotationBuilder];
GO

IF OBJECT_ID(N'dbo.TechspireAppData', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TechspireAppData
    (
        EntityType nvarchar(32) NOT NULL,
        EntityId nvarchar(128) NOT NULL,
        OwnerId nvarchar(128) NULL,
        BusinessKey nvarchar(128) NULL,
        DataJson nvarchar(max) NOT NULL,
        CreatedAt datetime2(3) NOT NULL CONSTRAINT DF_TechspireAppData_CreatedAt DEFAULT SYSUTCDATETIME(),
        UpdatedAt datetime2(3) NOT NULL CONSTRAINT DF_TechspireAppData_UpdatedAt DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_TechspireAppData PRIMARY KEY CLUSTERED (EntityType, EntityId)
    );
END;
GO

IF NOT EXISTS
(
    SELECT 1 FROM sys.indexes
    WHERE object_id = OBJECT_ID(N'dbo.TechspireAppData')
      AND name = N'UX_TechspireAppData_QuotationNumber'
)
BEGIN
    CREATE UNIQUE INDEX UX_TechspireAppData_QuotationNumber
        ON dbo.TechspireAppData (BusinessKey)
        WHERE EntityType = N'quotations' AND BusinessKey IS NOT NULL;
END;
GO

IF DATABASE_PRINCIPAL_ID(N'TechspireApiRuntimeRole') IS NULL
    CREATE ROLE TechspireApiRuntimeRole;
GO

GRANT SELECT, INSERT, UPDATE, DELETE ON OBJECT::dbo.TechspireAppData
    TO TechspireApiRuntimeRole;
GO
