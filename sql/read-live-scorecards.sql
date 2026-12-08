-- Read the published scorecards the API would load from this database.
SET NOCOUNT ON;

SELECT organization.organization_code,
       organization.config_version,
       snapshot.config_hash,
       snapshot.payload
FROM cs.cs_organization AS organization
INNER JOIN cs.cs_config_snapshot AS snapshot
    ON snapshot.org = organization.organization_code
   AND snapshot.config_version = organization.config_version
ORDER BY organization.organization_code;
