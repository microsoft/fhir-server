-- Sharded deployments only (ADR 2611). Lives on the shard that owns the patient's bucket and points to a resource in that patient's
-- compartment whose home bucket belongs to another patient (the resource's primary patient), so single-patient and compartment
-- searches can find it without a fan-out.
CREATE TABLE dbo.CompartmentPointer
(
    PatientId                   varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    ResourceTypeId              smallint                NOT NULL,
    ResourceId                  varchar(128)            COLLATE Latin1_General_100_CS_AS NOT NULL,
    HomeBucket                  smallint                NOT NULL

    CONSTRAINT PKC_CompartmentPointer PRIMARY KEY CLUSTERED (PatientId, ResourceTypeId, ResourceId) WITH (DATA_COMPRESSION = PAGE)
)
GO
