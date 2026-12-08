SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
GO
CREATE SCHEMA cs;
GO
BEGIN TRANSACTION;
CREATE TABLE cs.cs_organization (
    organization_code nvarchar(32) NOT NULL PRIMARY KEY,
    config_version int NOT NULL CHECK (config_version > 0)
);
CREATE TABLE cs.cs_config_snapshot (
    org nvarchar(32) NOT NULL REFERENCES cs.cs_organization(organization_code),
    config_version int NOT NULL,
    config_hash varchar(64) NOT NULL,
    payload nvarchar(max) NOT NULL CHECK (ISJSON(payload)=1),
    PRIMARY KEY (org,config_version),
    UNIQUE (org,config_version,config_hash)
);
CREATE TABLE cs.cs_config_change (
    sequence bigint IDENTITY NOT NULL UNIQUE,
    org nvarchar(32) NOT NULL,
    change_id uniqueidentifier NOT NULL,
    maker nvarchar(256) NOT NULL,
    base_version int NOT NULL,
    state varchar(20) NOT NULL CHECK (state IN ('DRAFT','PENDING_APPROVAL','APPROVED','REJECTED')),
    payload nvarchar(max) NOT NULL CHECK (ISJSON(payload)=1),
    is_open bit NOT NULL,
    checker nvarchar(256) NULL,
    CHECK (checker <> maker),
    note nvarchar(1000) NULL,
    CHECK ((is_open=1 AND state IN ('DRAFT','PENDING_APPROVAL')) OR (is_open=0 AND state IN ('APPROVED','REJECTED'))),
    PRIMARY KEY (org,change_id),
    FOREIGN KEY (org,base_version) REFERENCES cs.cs_config_snapshot(org,config_version)
);
CREATE UNIQUE INDEX UX_config_open ON cs.cs_config_change(org) WHERE is_open=1;
CREATE TABLE cs.cs_config_audit (
    audit_id bigint IDENTITY NOT NULL PRIMARY KEY,
    org nvarchar(32) NOT NULL,
    change_id uniqueidentifier NOT NULL,
    actor nvarchar(256) NOT NULL,
    action varchar(20) NOT NULL,
    occurred_at datetimeoffset NOT NULL,
    config_version int NULL,
    before_hash varchar(64) NULL,
    after_hash varchar(64) NULL,
    before_json nvarchar(max) NULL CHECK (ISJSON(before_json)=1),
    after_json nvarchar(max) NOT NULL CHECK (ISJSON(after_json)=1),
    note nvarchar(1000) NULL,
    FOREIGN KEY (org,change_id) REFERENCES cs.cs_config_change(org,change_id),
    FOREIGN KEY (org,config_version,after_hash) REFERENCES cs.cs_config_snapshot(org,config_version,config_hash)
);
CREATE INDEX IX_config_audit_org ON cs.cs_config_audit(org,audit_id DESC);
CREATE TABLE cs.cs_evaluation (
    evaluation_id bigint IDENTITY NOT NULL UNIQUE,
    org nvarchar(32) NOT NULL,
    request_id uniqueidentifier NOT NULL,
    input_hash varchar(64) NOT NULL,
    account_key varchar(64) NOT NULL,
    masked_account nvarchar(24) NOT NULL,
    config_version int NOT NULL,
    config_hash varchar(64) NOT NULL,
    evaluated_at datetimeoffset NOT NULL,
    facts_cipher nvarchar(max) NOT NULL,
    result_json nvarchar(max) NOT NULL CHECK (ISJSON(result_json)=1),
    PRIMARY KEY (org,request_id),
    FOREIGN KEY (org,config_version,config_hash) REFERENCES cs.cs_config_snapshot(org,config_version,config_hash)
);
CREATE INDEX IX_evaluation_account ON cs.cs_evaluation(org,account_key,evaluated_at DESC);
CREATE INDEX IX_evaluation_time ON cs.cs_evaluation(org,evaluated_at DESC);
CREATE TABLE cs.cs_evaluation_fact (
    org nvarchar(32) NOT NULL, request_id uniqueidentifier NOT NULL, code nvarchar(200) NOT NULL,
    cipher nvarchar(max) NOT NULL,
    PRIMARY KEY (org,request_id,code),
    FOREIGN KEY (org,request_id) REFERENCES cs.cs_evaluation(org,request_id)
);
DECLARE @name sysname, @ddl nvarchar(max);
DECLARE runtime_tables CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM (VALUES
    ('cs_evaluation_gate'),('cs_evaluation_category'),('cs_evaluation_line')) AS names(name);
OPEN runtime_tables;
FETCH NEXT FROM runtime_tables INTO @name;
WHILE @@FETCH_STATUS=0
BEGIN
    SET @ddl=N'CREATE TABLE cs.'+QUOTENAME(@name)+N' (
        org nvarchar(32) NOT NULL, request_id uniqueidentifier NOT NULL, code nvarchar(200) NOT NULL,
        payload nvarchar(max) NOT NULL CHECK (ISJSON(payload)=1), PRIMARY KEY (org,request_id,code),
        FOREIGN KEY (org,request_id) REFERENCES cs.cs_evaluation(org,request_id))';
    EXEC sp_executesql @ddl;
    FETCH NEXT FROM runtime_tables INTO @name;
END;
CLOSE runtime_tables;
DEALLOCATE runtime_tables;
DECLARE rule_tables CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM (VALUES
    ('cs_org_constant'),('cs_request_field'),('cs_fact_definition'),('cs_fact_enum_value'),('cs_source_api'),
    ('cs_source_api_param'),('cs_fact_source_binding'),('cs_gate'),('cs_category'),('cs_category_rule'),
    ('cs_parameter'),('cs_band'),('cs_grade')) AS names(name);
OPEN rule_tables;
FETCH NEXT FROM rule_tables INTO @name;
WHILE @@FETCH_STATUS=0
BEGIN
    SET @ddl=N'CREATE TABLE cs.'+QUOTENAME(@name)+N' (
        org nvarchar(32) NOT NULL, config_version int NOT NULL, code nvarchar(250) NOT NULL,
        payload nvarchar(max) NOT NULL CHECK (ISJSON(payload)=1), PRIMARY KEY (org,config_version,code),
        FOREIGN KEY (org,config_version) REFERENCES cs.cs_config_snapshot(org,config_version))';
    EXEC sp_executesql @ddl;
    FETCH NEXT FROM rule_tables INTO @name;
END;
CLOSE rule_tables;
DEALLOCATE rule_tables;
CREATE ROLE cs_app;
GRANT SELECT, INSERT ON SCHEMA::cs TO cs_app;
GRANT UPDATE ON cs.cs_organization(config_version) TO cs_app;
GRANT UPDATE ON cs.cs_config_change(state,payload,checker,note,is_open) TO cs_app;
COMMIT;
GO
