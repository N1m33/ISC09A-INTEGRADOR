/* =============================================================================
   AeroPark · Esquema para Azure SQL Database (T-SQL)
   Base: estacionamientosql (servidor estacionamientosql.database.windows.net)

   - Todo vive en el esquema [aeropark] para no tocar las tablas existentes
     (dbo.cajones, dbo.historial_asignaciones).
   - Es idempotente: se puede ejecutar varias veces sin romper nada.
   - El backend lo ejecuta solo al arrancar (SqlParkingStore.EnsureSchemaAsync),
     pero también se puede correr a mano en el Editor de consultas del portal.
   ============================================================================= */

IF SCHEMA_ID(N'aeropark') IS NULL EXEC(N'CREATE SCHEMA aeropark');
GO

IF OBJECT_ID(N'aeropark.Customers', N'U') IS NULL
CREATE TABLE aeropark.Customers (
    Id               NVARCHAR(64)  NOT NULL PRIMARY KEY,
    ExternalId       NVARCHAR(128) NULL,
    Nombre           NVARCHAR(200) NOT NULL,
    CorreoCifrado    NVARCHAR(512) NOT NULL,
    CorreoHash       NVARCHAR(128) NOT NULL,
    TelefonoCifrado  NVARCHAR(512) NOT NULL,
    PasswordHash     NVARCHAR(512) NOT NULL,
    PasswordSalt     NVARCHAR(256) NOT NULL,
    Idioma           NVARCHAR(10)  NOT NULL DEFAULT N'es-MX',
    Estado           NVARCHAR(20)  NOT NULL DEFAULT N'ACTIVE',
    Role             NVARCHAR(20)  NOT NULL DEFAULT N'CUSTOMER',
    CreatedAt        DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt        DATETIME2     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_Customers_CorreoHash')
    CREATE UNIQUE INDEX UX_Customers_CorreoHash ON aeropark.Customers (CorreoHash);
GO

IF OBJECT_ID(N'aeropark.Vehicles', N'U') IS NULL
CREATE TABLE aeropark.Vehicles (
    Id                NVARCHAR(64)  NOT NULL PRIMARY KEY,
    CustomerId        NVARCHAR(64)  NOT NULL REFERENCES aeropark.Customers(Id),
    PlacaNormalizada  NVARCHAR(16)  NOT NULL,
    Alias             NVARCHAR(100) NULL,
    Marca             NVARCHAR(60)  NULL,
    Modelo            NVARCHAR(100) NULL,
    Color             NVARCHAR(60)  NULL,
    EsPredeterminado  BIT           NOT NULL DEFAULT 0,
    IsActive          BIT           NOT NULL DEFAULT 1,
    CreatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt         DATETIME2     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Vehicles_Placa')
    CREATE INDEX IX_Vehicles_Placa ON aeropark.Vehicles (PlacaNormalizada);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Vehicles_Customer')
    CREATE INDEX IX_Vehicles_Customer ON aeropark.Vehicles (CustomerId);
GO

IF OBJECT_ID(N'aeropark.ParkingBays', N'U') IS NULL
CREATE TABLE aeropark.ParkingBays (
    Id              NVARCHAR(64)  NOT NULL PRIMARY KEY,
    BayNumber       INT           NOT NULL,
    Name            NVARCHAR(60)  NOT NULL,
    TerminalId      NVARCHAR(60)  NOT NULL DEFAULT N't1-agu-main',
    Status          NVARCHAR(20)  NOT NULL DEFAULT N'free',
    CurrentPlate    NVARCHAR(20)  NOT NULL DEFAULT N'—',
    CurrentVehicle  NVARCHAR(100) NOT NULL DEFAULT N'Despejado',
    SensorDistance  NVARCHAR(20)  NOT NULL DEFAULT N'> 150 cm',
    OccupiedSince   DATETIME2     NULL,
    RatePerHour     DECIMAL(10,2) NOT NULL DEFAULT 45.00,
    CreatedAt       DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt       DATETIME2     NULL
);
GO

IF OBJECT_ID(N'aeropark.Bookings', N'U') IS NULL
CREATE TABLE aeropark.Bookings (
    Id           NVARCHAR(64)  NOT NULL PRIMARY KEY,
    CustomerId   NVARCHAR(64)  NOT NULL,
    VehicleId    NVARCHAR(64)  NOT NULL,
    ZoneId       NVARCHAR(30)  NOT NULL,
    FechaInicio  DATETIME2     NOT NULL,
    FechaFin     DATETIME2     NOT NULL,
    MontoTotal   DECIMAL(10,2) NOT NULL,
    Moneda       NVARCHAR(3)   NOT NULL DEFAULT N'MXN',
    Estado       NVARCHAR(20)  NOT NULL DEFAULT N'CONFIRMED',
    CodigoQr     NVARCHAR(64)  NOT NULL,
    CreatedAt    DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt    DATETIME2     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Bookings_Customer')
    CREATE INDEX IX_Bookings_Customer ON aeropark.Bookings (CustomerId);
GO

IF OBJECT_ID(N'aeropark.Stays', N'U') IS NULL
CREATE TABLE aeropark.Stays (
    Id                NVARCHAR(64)  NOT NULL PRIMARY KEY,
    BookingId         NVARCHAR(64)  NULL,
    PlacaNormalizada  NVARCHAR(16)  NOT NULL,
    CarrilEntrada     NVARCHAR(40)  NOT NULL,
    FechaIngreso      DATETIME2     NOT NULL,
    CarrilSalida      NVARCHAR(40)  NULL,
    FechaSalida       DATETIME2     NULL,
    MontoCalculado    DECIMAL(10,2) NOT NULL DEFAULT 0,
    EstadoCobro       NVARCHAR(20)  NOT NULL DEFAULT N'PENDING',
    CreatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt         DATETIME2     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Stays_Placa')
    CREATE INDEX IX_Stays_Placa ON aeropark.Stays (PlacaNormalizada, FechaSalida);
GO

IF OBJECT_ID(N'aeropark.Tariffs', N'U') IS NULL
CREATE TABLE aeropark.Tariffs (
    Id                       NVARCHAR(64)  NOT NULL PRIMARY KEY,
    Version                  INT           NOT NULL,
    FraccionMinutos          INT           NOT NULL,
    CostoFraccion            DECIMAL(10,2) NOT NULL,
    TopeDiario               DECIMAL(10,2) NOT NULL,
    ToleranciaSalidaMinutos  INT           NOT NULL,
    VigenciaDesde            DATETIME2     NOT NULL,
    VigenciaHasta            DATETIME2     NULL,
    IsActive                 BIT           NOT NULL DEFAULT 1,
    CreatedAt                DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt                DATETIME2     NULL
);
GO

IF OBJECT_ID(N'aeropark.ListEntries', N'U') IS NULL
CREATE TABLE aeropark.ListEntries (
    Id                NVARCHAR(64)  NOT NULL PRIMARY KEY,
    PlacaNormalizada  NVARCHAR(16)  NOT NULL,
    TipoLista         NVARCHAR(20)  NOT NULL,
    Justificacion     NVARCHAR(300) NOT NULL,
    VigenciaHasta     DATETIME2     NULL,
    IsActive          BIT           NOT NULL DEFAULT 1,
    CreatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt         DATETIME2     NULL
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ListEntries_Placa')
    CREATE INDEX IX_ListEntries_Placa ON aeropark.ListEntries (PlacaNormalizada);
GO

IF OBJECT_ID(N'aeropark.SecurityAlerts', N'U') IS NULL
CREATE TABLE aeropark.SecurityAlerts (
    Id                     NVARCHAR(64)  NOT NULL PRIMARY KEY,
    PlacaNormalizada       NVARCHAR(16)  NOT NULL,
    DelitoReportado        NVARCHAR(300) NOT NULL,
    FuenteBoletin          NVARCHAR(200) NOT NULL,
    ConfianzaCoincidencia  FLOAT         NOT NULL,
    EstadoDictamen         NVARCHAR(30)  NOT NULL,
    DictaminadoPor         NVARCHAR(100) NULL,
    JustificacionDictamen  NVARCHAR(500) NULL,
    FechaDictamen          DATETIME2     NULL,
    CreatedAt              DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedAt              DATETIME2     NULL
);
GO

IF OBJECT_ID(N'aeropark.AccessEvents', N'U') IS NULL
CREATE TABLE aeropark.AccessEvents (
    Id                 NVARCHAR(64)  NOT NULL PRIMARY KEY,
    LaneId             NVARCHAR(40)  NOT NULL,
    LaneType           NVARCHAR(20)  NOT NULL,
    PlacaNormalizada   NVARCHAR(20)  NOT NULL,
    ConfianzaLpr       FLOAT         NOT NULL,
    Decision           NVARCHAR(30)  NOT NULL,
    Motivo             NVARCHAR(500) NOT NULL,
    EvidenciaImageUrl  NVARCHAR(1000) NULL,
    Timestamp          DATETIME2     NOT NULL,
    CreatedAt          DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_AccessEvents_Timestamp')
    CREATE INDEX IX_AccessEvents_Timestamp ON aeropark.AccessEvents (Timestamp DESC);
GO

-- Ingresos sin efectivo por día (zona horaria de México)
IF OBJECT_ID(N'aeropark.DailyRevenue', N'U') IS NULL
CREATE TABLE aeropark.DailyRevenue (
    Dia    DATE          NOT NULL PRIMARY KEY,
    Monto  DECIMAL(12,2) NOT NULL DEFAULT 0
);
GO

-- Estado general clave/valor (p. ej. BarrierStatus)
IF OBJECT_ID(N'aeropark.SystemState', N'U') IS NULL
CREATE TABLE aeropark.SystemState (
    [Key]      NVARCHAR(60)  NOT NULL PRIMARY KEY,
    [Value]    NVARCHAR(400) NOT NULL,
    UpdatedAt  DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
GO

/* ---------------------------------------------------------------------------
   Datos que manda la Raspberry por IoT Hub (Event Grid -> backend)
   --------------------------------------------------------------------------- */

-- Copia del registro de acceso de la Raspberry (tabla "Accesos" de smart_parking.py)
IF OBJECT_ID(N'aeropark.EdgeAccesos', N'U') IS NULL
CREATE TABLE aeropark.EdgeAccesos (
    Id               NVARCHAR(80)  NOT NULL PRIMARY KEY,
    Placa            NVARCHAR(20)  NOT NULL,
    Estado           NVARCHAR(20)  NOT NULL,
    TipoAsignacion   NVARCHAR(20)  NULL,
    EspacioAsignado  INT           NULL,
    EspacioReal      INT           NULL,
    HoraEntrada      NVARCHAR(25)  NULL,
    HoraEstacionado  NVARCHAR(25)  NULL,
    HoraSalida       NVARCHAR(25)  NULL,
    FotoEntrada      NVARCHAR(300) NULL,
    FotoSalida       NVARCHAR(300) NULL,
    Minutos          INT           NOT NULL DEFAULT 0,
    Total            DECIMAL(10,2) NOT NULL DEFAULT 0,
    CobroRegistrado  BIT           NOT NULL DEFAULT 0,
    DeviceId         NVARCHAR(100) NULL,
    UpdatedAt        DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_EdgeAccesos_Estado')
    CREATE INDEX IX_EdgeAccesos_Estado ON aeropark.EdgeAccesos (Estado, Placa);
GO

-- Último estado completo de cada dispositivo (plumas, semáforos, emergencia...)
IF OBJECT_ID(N'aeropark.EdgeEstado', N'U') IS NULL
CREATE TABLE aeropark.EdgeEstado (
    DeviceId     NVARCHAR(100)  NOT NULL PRIMARY KEY,
    EstadoJson   NVARCHAR(MAX)  NOT NULL,
    RecibidoEn   DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME()
);
GO
