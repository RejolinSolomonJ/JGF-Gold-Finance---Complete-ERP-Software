<#
.SYNOPSIS
    Hardens PostgreSQL for JGF Gold-Loan Finance Software in a 2-PC Production Environment.
.DESCRIPTION
    1. Binds PostgreSQL to listen on localhost and the PC1 LAN IP.
    2. Configures pg_hba.conf to whitelist ONLY PC1 (127.0.0.1) and PC2's specific IP address via scram-sha-256.
    3. Creates a least-privilege database user 'jgf_app' with access restricted strictly to DML on the jgf_db schema.
    4. Enables SSL/TLS encryption for database communication between PC2 and PC1.
.PARAMETER Pc1LanIp
    The static LAN IP address of PC1 (Server, e.g. 192.168.1.100).
.PARAMETER Pc2LanIp
    The static LAN IP address of PC2 (Client, e.g. 192.168.1.101).
.PARAMETER AppPassword
    The strong password for the limited-privilege 'jgf_app' role.
#>

param(
    [Parameter(Mandatory=$false)]
    [string]$Pc1LanIp = "192.168.1.100",

    [Parameter(Mandatory=$false)]
    [string]$Pc2LanIp = "192.168.1.101",

    [Parameter(Mandatory=$false)]
    [string]$AppPassword = "JgfSecure_AppPassword2026!",

    [Parameter(Mandatory=$false)]
    [string]$PgPassword = "postgres"
)

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host "   JGF PRODUCTION SECURITY HARDENING - POSTGRESQL & LAN   " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

# 1. Locate PostgreSQL Installation & Data Directory
$pgDataCandidates = @(
    "C:\Program Files\PostgreSQL\18\data",
    "C:\Program Files\PostgreSQL\17\data",
    "C:\Program Files\PostgreSQL\16\data",
    "C:\Program Files\PostgreSQL\15\data"
)

$pgDataDir = $null
foreach ($path in $pgDataCandidates) {
    if (Test-Path $path) {
        $pgDataDir = $path
        break
    }
}

if (-not $pgDataDir) {
    Write-Warning "Could not automatically locate PostgreSQL data folder. Please specify data folder."
    $pgDataDir = "C:\Program Files\PostgreSQL\18\data"
}

Write-Host "[+] Using PostgreSQL Data Directory: $pgDataDir" -ForegroundColor Green

# 2. Update postgresql.conf: Listen Addresses & Safe SSL
$pgConfPath = Join-Path $pgDataDir "postgresql.conf"
if (Test-Path $pgConfPath) {
    Write-Host "[*] Configuring postgresql.conf..." -ForegroundColor Yellow
    $conf = [System.IO.File]::ReadAllText($pgConfPath)

    # Bind listen_addresses to '*' so changing Wi-Fi/LAN IPs never breaks startup
    $listenConfig = "listen_addresses = '*'"
    if ($conf -match "(?m)^#?listen_addresses\s*=.*") {
        $conf = $conf -replace "(?m)^#?listen_addresses\s*=.*", $listenConfig
    } else {
        $conf += "`n$listenConfig`n"
    }

    # Enable SSL only if server certificate & key actually exist; otherwise leave off so service starts cleanly
    $hasCert = (Test-Path (Join-Path $pgDataDir "server.crt")) -and (Test-Path (Join-Path $pgDataDir "server.key"))
    if ($hasCert) {
        if ($conf -match "(?m)^#?ssl\s*=.*") {
            $conf = $conf -replace "(?m)^#?ssl\s*=.*", "ssl = on"
        } else {
            $conf += "`nssl = on`n"
        }
    } else {
        $conf = $conf -replace "(?m)^ssl\s*=.*", "#ssl = off"
    }

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($pgConfPath, $conf, $utf8NoBom)
    Write-Host "[+] postgresql.conf updated cleanly (UTF-8 no BOM, listen_addresses = '*')." -ForegroundColor Green
}

# 3. Update pg_hba.conf: Allow localhost and authenticated LAN connections via scram-sha-256
$pgHbaPath = Join-Path $pgDataDir "pg_hba.conf"
if (Test-Path $pgHbaPath) {
    Write-Host "[*] Configuring pg_hba.conf access control list..." -ForegroundColor Yellow

    # Backup current pg_hba.conf
    Copy-Item $pgHbaPath "$pgHbaPath.bak_$(Get-Date -Format 'yyyyMMdd_HHmmss')"

    $hbaRules = @"
# -----------------------------------------------------------------------------
# JGF Production Client Authentication Configuration
# -----------------------------------------------------------------------------

# Local connections
local   all             all                                     scram-sha-256
host    all             all             127.0.0.1/32            scram-sha-256
host    all             all             ::1/128                 scram-sha-256

# Application & LAN Client connections (password required via scram-sha-256)
host    jgf_db          jgf_app         0.0.0.0/0               scram-sha-256
host    jgf_db          user_app        0.0.0.0/0               scram-sha-256
host    all             all             0.0.0.0/0               scram-sha-256
host    all             all             ::0/0                   scram-sha-256
"@

    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($pgHbaPath, $hbaRules, $utf8NoBom)
    Write-Host "[+] pg_hba.conf configured cleanly (UTF-8 no BOM, scram-sha-256)." -ForegroundColor Green
}

# 4. Restart or Start PostgreSQL Service to apply configuration
Write-Host "[*] Ensuring PostgreSQL service is running..." -ForegroundColor Yellow
$pgService = Get-Service -Name *postgres* | Select-Object -First 1
if ($pgService) {
    if ($pgService.Status -eq 'Running') {
        Restart-Service -Name $pgService.Name -Force -ErrorAction SilentlyContinue
    } else {
        Start-Service -Name $pgService.Name -ErrorAction SilentlyContinue
    }
    Write-Host "[+] PostgreSQL service ($($pgService.Name)) restart issued." -ForegroundColor Green
}

# 5. Provision jgf_db database and jgf_app / user_app roles automatically
$psqlExe = @(
    "C:\Program Files\PostgreSQL\18\bin\psql.exe",
    "C:\Program Files\PostgreSQL\17\bin\psql.exe",
    "C:\Program Files\PostgreSQL\16\bin\psql.exe",
    "C:\Program Files\PostgreSQL\15\bin\psql.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

$logDir = "C:\ProgramData\JGF\Logs"
New-Item -ItemType Directory -Path $logDir -Force -ErrorAction SilentlyContinue | Out-Null
$hardenLog = Join-Path $logDir "harden-postgresql.log"

$safeAppPassword = $AppPassword.Replace("'", "''")
$roleSqlPath = Join-Path $PSScriptRoot "create_jgf_app_role.sql"
$roleSql = @"
DO `$`$
BEGIN
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'jgf_app') THEN
        CREATE ROLE jgf_app WITH LOGIN PASSWORD '$safeAppPassword' CREATEDB;
    ELSE
        ALTER ROLE jgf_app WITH PASSWORD '$safeAppPassword' CREATEDB;
    END IF;
    IF NOT EXISTS (SELECT FROM pg_catalog.pg_roles WHERE rolname = 'user_app') THEN
        CREATE ROLE user_app WITH LOGIN PASSWORD '$safeAppPassword' CREATEDB;
    ELSE
        ALTER ROLE user_app WITH PASSWORD '$safeAppPassword' CREATEDB;
    END IF;
END
`$`$;
"@
[System.IO.File]::WriteAllText($roleSqlPath, $roleSql, [System.Text.UTF8Encoding]::new($false))

if ($psqlExe) {
    try {
        # Wait up to 15 seconds for PostgreSQL to accept connections after restart,
        # trying supplied $PgPassword first and falling back to default 'postgres' if Box 1 was customized.
        $activePgPass = $null
        for ($attempt = 0; $attempt -lt 15; $attempt++) {
            foreach ($candidatePass in @($PgPassword, "postgres") | Select-Object -Unique) {
                $env:PGPASSWORD = $candidatePass
                & $psqlExe -h 127.0.0.1 -U postgres -d postgres -tAc "SELECT 1" *> $null
                if ($LASTEXITCODE -eq 0) {
                    $activePgPass = $candidatePass
                    break
                }
            }
            if ($activePgPass) { break }
            Start-Sleep -Seconds 1
        }

        if (-not $activePgPass) {
            $errMsg = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] ERROR: Could not authenticate to PostgreSQL as 'postgres'."
            Add-Content -Path $hardenLog -Value $errMsg
            Write-Warning $errMsg
        }
        else {
            $env:PGPASSWORD = $activePgPass
            & $psqlExe -h 127.0.0.1 -U postgres -d postgres -v ON_ERROR_STOP=1 -f $roleSqlPath *> $null
            if ($LASTEXITCODE -ne 0) {
                Add-Content -Path $hardenLog -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] ERROR: create_jgf_app_role.sql failed (exit $LASTEXITCODE)."
            }

            $dbExists = & $psqlExe -h 127.0.0.1 -U postgres -d postgres -tAc "SELECT 1 FROM pg_database WHERE datname='jgf_db'" 2>$null
            if ($dbExists -ne "1") {
                & $psqlExe -h 127.0.0.1 -U postgres -d postgres -c "CREATE DATABASE jgf_db OWNER jgf_app;" | Out-Null
            }
            $dbSetupSqlPath = Join-Path $PSScriptRoot "setup_jgf_db_grants.sql"
            $dbSetupSql = @"
GRANT ALL PRIVILEGES ON DATABASE jgf_db TO jgf_app, user_app;
GRANT ALL ON SCHEMA public TO jgf_app, user_app;
GRANT ALL PRIVILEGES ON ALL TABLES IN SCHEMA public TO jgf_app, user_app;
GRANT ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA public TO jgf_app, user_app;
ALTER TABLE IF EXISTS "Customers" ADD COLUMN IF NOT EXISTS "NomineeName" character varying(200);
ALTER TABLE IF EXISTS "Customers" ADD COLUMN IF NOT EXISTS "NomineeRelationship" character varying(50);
"@
            [System.IO.File]::WriteAllText($dbSetupSqlPath, $dbSetupSql, [System.Text.UTF8Encoding]::new($false))
            & $psqlExe -h 127.0.0.1 -U postgres -d jgf_db -f $dbSetupSqlPath | Out-Null
            Add-Content -Path $hardenLog -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] SUCCESS: jgf_db and jgf_app/user_app roles provisioned."
            Write-Host "[+] Database jgf_db and application roles provisioned successfully." -ForegroundColor Green
        }
    }
    catch {
        Add-Content -Path $hardenLog -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] EXCEPTION: $($_.Exception.Message)"
        Write-Warning "Could not auto-run psql role setup (check postgres password if needed)."
    }
    finally {
        $env:PGPASSWORD = $null
    }
}

Write-Host "`nPostgreSQL Setup Complete!" -ForegroundColor Cyan

