--DROP TYPE dbo.CompartmentPointerList
GO
CREATE TYPE dbo.CompartmentPointerList AS TABLE
(
    PatientId            varchar(128)        COLLATE Latin1_General_100_CS_AS NOT NULL
   ,ResourceTypeId       smallint            NOT NULL
   ,ResourceId           varchar(128)        COLLATE Latin1_General_100_CS_AS NOT NULL
   ,HomeBucket           smallint            NOT NULL

    PRIMARY KEY (PatientId, ResourceTypeId, ResourceId)
)
GO
