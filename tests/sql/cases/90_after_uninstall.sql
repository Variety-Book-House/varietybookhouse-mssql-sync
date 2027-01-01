-- After uninstall.sql: nothing of ours may be left.
DECLARE @ok bit, @n int;
SELECT @n = COUNT(*) FROM sys.triggers WHERE name LIKE N'trg[_]VBH%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no VBH triggers left', @ok;
SELECT @n = COUNT(*) FROM sys.tables WHERE name LIKE N'VBH[_]%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no VBH tables left', @ok;
SELECT @n = COUNT(*) FROM sys.service_queues WHERE name LIKE N'VBH[_]%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: queue gone', @ok;
SELECT @n = COUNT(*) FROM sys.services WHERE name LIKE N'//VBH/%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: service gone', @ok;
SELECT @n = COUNT(*) FROM sys.service_contracts WHERE name LIKE N'//VBH/%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: contract gone', @ok;
SELECT @n = COUNT(*) FROM sys.service_message_types WHERE name LIKE N'//VBH/%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: message type gone', @ok;
SELECT @n = COUNT(*) FROM sys.views WHERE name LIKE N'VBH[_]%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no VBH views left', @ok;
SELECT @n = COUNT(*) FROM sys.procedures WHERE name LIKE N'VBH[_]%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no VBH procedures left', @ok;
SELECT @n = COUNT(*) FROM sys.objects WHERE name LIKE N'%VBH[_]%' AND type NOT IN ('S', 'IT');
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no object with VBH_ in its name left (constraints, defaults, ...)', @ok;
SELECT @n = COUNT(*) FROM sys.conversation_endpoints WHERE far_service LIKE N'//VBH/%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no conversation endpoints left', @ok;
SELECT @n = COUNT(*) FROM sys.transmission_queue WHERE to_service_name LIKE N'//VBH/%' OR from_service_name LIKE N'//VBH/%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: nothing left in the transmission queue', @ok;
SELECT @n = COUNT(*) FROM sys.database_permissions dp WHERE dp.class = 1 AND dp.major_id <> 0 AND OBJECT_NAME(dp.major_id) IS NULL;
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no dangling object permissions', @ok;
SELECT @n = COUNT(*) FROM sys.database_principals WHERE name LIKE N'vbh[_]%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no vbh_* database users left (after drop-sync-login)', @ok;
SELECT @n = COUNT(*) FROM sys.server_principals WHERE name LIKE N'vbh[_]%';
SET @ok = CASE WHEN @n = 0 THEN 1 ELSE 0 END;  EXEC #chk N'uninstall: no vbh_* server logins left', @ok;
-- the source tables are still usable, with no extra columns
SET @ok = CASE WHEN COL_LENGTH(N'dbo.Product_Info', N'vbh_x') IS NULL
               AND (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Product_Info')) = 37
               AND (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Admin_Stock')) = 7 THEN 1 ELSE 0 END;
EXEC #chk N'uninstall: Product_Info / Admin_Stock keep their original columns', @ok;
-- Broker deliberately left enabled
SET @ok = CASE WHEN EXISTS (SELECT 1 FROM sys.databases WHERE database_id = DB_ID() AND is_broker_enabled = 1) THEN 1 ELSE 0 END;
EXEC #chk N'uninstall: Service Broker deliberately left enabled (documented)', @ok;
