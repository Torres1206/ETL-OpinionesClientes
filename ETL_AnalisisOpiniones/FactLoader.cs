using Microsoft.Data.SqlClient;
using System;

public static class FactLoader
{
    public static void CargarFacts(SqlConnection connection)
    {
        Console.WriteLine();
        Console.WriteLine("========================================");
        Console.WriteLine(" CARGA DE FACTS - DATA WAREHOUSE");
        Console.WriteLine("========================================");

        using var transaction = connection.BeginTransaction(
            System.Data.IsolationLevel.Serializable);

        try
        {
            // Identificador original para evitar duplicados.
            Ejecutar(connection, transaction, """
                IF COL_LENGTH(
                    'DW_OpinionesClientes.dbo.FactOpiniones',
                    'IdOrigen'
                ) IS NULL
                BEGIN
                    ALTER TABLE DW_OpinionesClientes.dbo.FactOpiniones
                    ADD IdOrigen NVARCHAR(100) NULL;
                END;
                """);

            // Restricción contra cargas duplicadas.
            Ejecutar(connection, transaction, """
                IF NOT EXISTS (
                    SELECT 1
                    FROM DW_OpinionesClientes.sys.indexes
                    WHERE name = 'UX_FactOpiniones_Origen'
                    AND object_id = OBJECT_ID(
                        'DW_OpinionesClientes.dbo.FactOpiniones'
                    )
                )
                BEGIN
                    CREATE UNIQUE INDEX UX_FactOpiniones_Origen
                    ON DW_OpinionesClientes.dbo.FactOpiniones
                    (FuenteKey, IdOrigen)
                    WHERE IdOrigen IS NOT NULL;
                END;
                """);

            string sql = """
                SET NOCOUNT ON;

                -- UNIFICACION DE LAS FUENTES

                SELECT *
                INTO #OpinionesOrigen
                FROM
                (
                    -- ENCUESTAS

                    SELECT
                        CONVERT(NVARCHAR(100), s.IdOpinion)
                            AS IdOrigen,

                        TRY_CONVERT(INT, s.IdCliente)
                            AS ClienteID,

                        TRY_CONVERT(INT, s.IdProducto)
                            AS ProductoID,

                        CAST(s.Fecha AS DATE) AS Fecha,

                        CONVERT(NVARCHAR(MAX), s.Comentario)
                            AS Comentario,

                        CAST(s.PuntajeSatisfaccion
                            AS DECIMAL(3,2)) AS Calificacion,

                        CASE c.NombreClasificacion
                            WHEN 'Positiva' THEN 'Positivo'
                            WHEN 'Negativa' THEN 'Negativo'
                            WHEN 'Neutra' THEN 'Neutro'
                        END AS Sentimiento,

                        'Encuestas internas' AS Fuente,

                        CAST(s.PuntajeSatisfaccion * 20.0
                            AS DECIMAL(5,2))
                            AS NivelSatisfaccion,

                        1 AS RequiereCliente

                    FROM AnalisisOpinionesClientes.dbo.Surveys s

                    LEFT JOIN
                        AnalisisOpinionesClientes.dbo.Clasificacion c
                        ON s.IdClasificacion = c.IdClasificacion

                    UNION ALL

                    -- RESENAS WEB

                    SELECT
                        CONVERT(NVARCHAR(100), w.IdReview),
                        TRY_CONVERT(INT, w.IdCliente),
                        TRY_CONVERT(INT, w.IdProducto),
                        CAST(w.Fecha AS DATE),
                        CONVERT(NVARCHAR(MAX), w.Comentario),
                        CAST(w.Rating AS DECIMAL(3,2)),

                        CASE
                            WHEN w.Rating BETWEEN 4 AND 5
                                THEN 'Positivo'
                            WHEN w.Rating BETWEEN 1 AND 2
                                THEN 'Negativo'
                            WHEN w.Rating = 3
                                THEN 'Neutro'
                        END,

                        'Reseñas web',

                        CAST(NULL AS DECIMAL(5,2)),

                        1

                    FROM
                        AnalisisOpinionesClientes.dbo.Web_Reviews w

                    UNION ALL

                    -- COMENTARIOS DE REDES SOCIALES

                    SELECT
                        CONVERT(NVARCHAR(100), s.IdComment),
                        TRY_CONVERT(INT, s.IdCliente),
                        TRY_CONVERT(INT, s.IdProducto),
                        CAST(s.Fecha AS DATE),
                        CONVERT(NVARCHAR(MAX), s.Comentario),

                        CAST(NULL AS DECIMAL(3,2)),

                        CASE
                            WHEN s.Comentario LIKE '%mala calidad%'
                              OR s.Comentario LIKE '%pésima%'
                              OR s.Comentario LIKE '%no cumple%'
                              OR s.Comentario LIKE '%no funciona%'
                              OR s.Comentario LIKE '%decepcionado%'
                              OR s.Comentario LIKE '%dañado%'
                              OR s.Comentario LIKE '%insatisfecho%'
                              OR s.Comentario LIKE '%envío tardío%'
                                THEN 'Negativo'

                            WHEN s.Comentario LIKE '%me encanta%'
                              OR s.Comentario LIKE '%excelente%'
                              OR s.Comentario LIKE '%muy satisfecho%'
                              OR s.Comentario LIKE '%calidad superior%'
                              OR s.Comentario LIKE '%funciona perfecto%'
                              OR s.Comentario LIKE '%gran relación%'
                              OR s.Comentario LIKE '%muy contento%'
                                THEN 'Positivo'

                            WHEN s.Comentario LIKE '%información suficiente%'
                OR s.Comentario LIKE '%cumple su función%'
                OR s.Comentario LIKE '%entrega correcta%'
                OR s.Comentario LIKE '%satisface lo básico%'
                OR s.Comentario LIKE '%sin mayor novedad%'
                OR s.Comentario LIKE '%es lo que esperaba%'
                  THEN 'Neutro'
                             

                            ELSE NULL
                        END,

                        'Redes sociales',

                        CAST(NULL AS DECIMAL(5,2)),

                        CASE
                            WHEN s.IdCliente IS NULL THEN 0
                            ELSE 1
                        END

                    FROM
                        AnalisisOpinionesClientes.dbo.Social_Comments s

                ) AS Origen;


                -- TOTAL DE REGISTROS PROCESADOS

                DECLARE @Procesados INT;

                SELECT @Procesados = COUNT(*)
                FROM #OpinionesOrigen;


                -- BUSQUEDA DE CLAVES DIMENSIONALES

                SELECT
                    o.IdOrigen,
                    p.ProductoKey,
                    c.ClienteKey,
                    f.FechaKey,
                    fu.FuenteKey,
                    se.SentimientoKey,
                    o.Comentario,
                    o.Calificacion,
                    o.NivelSatisfaccion,

                    ROW_NUMBER() OVER (
                        PARTITION BY fu.FuenteKey, o.IdOrigen
                        ORDER BY f.FechaKey
                    ) AS NumeroFila

                INTO #OpinionesValidas

                FROM #OpinionesOrigen o

                INNER JOIN
                (
                    SELECT ProductoID,
                           MIN(ProductoKey) AS ProductoKey
                    FROM DW_OpinionesClientes.dbo.DimProducto
                    GROUP BY ProductoID
                    HAVING COUNT(*) = 1
                ) p
                    ON p.ProductoID = o.ProductoID

                LEFT JOIN
                (
                    SELECT ClienteID,
                           MIN(ClienteKey) AS ClienteKey
                    FROM DW_OpinionesClientes.dbo.DimCliente
                    GROUP BY ClienteID
                    HAVING COUNT(*) = 1
                ) c
                    ON c.ClienteID = o.ClienteID

                INNER JOIN
                    DW_OpinionesClientes.dbo.DimFecha f
                    ON f.Fecha = o.Fecha

                INNER JOIN
                    DW_OpinionesClientes.dbo.DimFuente fu
                    ON fu.NombreFuente COLLATE DATABASE_DEFAULT =
                       o.Fuente COLLATE DATABASE_DEFAULT

                INNER JOIN
                    DW_OpinionesClientes.dbo.DimSentimiento se
                    ON se.NombreSentimiento COLLATE DATABASE_DEFAULT =
                       o.Sentimiento COLLATE DATABASE_DEFAULT

                WHERE o.IdOrigen IS NOT NULL

                  AND LTRIM(RTRIM(o.IdOrigen)) <> ''

                  AND o.Comentario IS NOT NULL

                  AND LTRIM(RTRIM(o.Comentario)) <> ''

                  AND (
                      o.RequiereCliente = 0
                      OR c.ClienteKey IS NOT NULL
                  )

                  AND (
                      o.Calificacion IS NULL
                      OR o.Calificacion BETWEEN 1 AND 5
                  );


                -- CONTADORES DE VALIDACION

                DECLARE @Validos INT;
                DECLARE @Rechazados INT;
                DECLARE @Insertados INT;
                DECLARE @Duplicados INT;

                SELECT @Validos = COUNT(*)
                FROM #OpinionesValidas;

                SET @Rechazados = @Procesados - @Validos;


                -- CARGA INCREMENTAL DE FACTOPINIONES

                INSERT INTO DW_OpinionesClientes.dbo.FactOpiniones
                (
                    ProductoKey,
                    ClienteKey,
                    FechaKey,
                    FuenteKey,
                    SentimientoKey,
                    TextoOpinion,
                    Calificacion,
                    NivelSatisfaccion,
                    ConteoOpinion,
                    FechaCarga,
                    IdOrigen
                )

                SELECT
                    v.ProductoKey,
                    v.ClienteKey,
                    v.FechaKey,
                    v.FuenteKey,
                    v.SentimientoKey,
                    v.Comentario,
                    v.Calificacion,
                    v.NivelSatisfaccion,
                    1,
                    GETDATE(),
                    v.IdOrigen

                FROM #OpinionesValidas v

                WHERE v.NumeroFila = 1

                AND NOT EXISTS
                (
                    SELECT 1
                    FROM DW_OpinionesClientes.dbo.FactOpiniones f
                    WHERE f.FuenteKey = v.FuenteKey

                    AND f.IdOrigen COLLATE DATABASE_DEFAULT =
                        v.IdOrigen COLLATE DATABASE_DEFAULT
                );

                SET @Insertados = @@ROWCOUNT;

                SET @Duplicados = @Validos - @Insertados;


                -- RESUMEN FINAL

                SELECT
                    @Procesados AS Procesados,
                    @Insertados AS Insertados,
                    @Duplicados AS Duplicados,
                    @Rechazados AS Rechazados,

                    (
                        SELECT COUNT(*)
                        FROM DW_OpinionesClientes.dbo.FactOpiniones
                    ) AS TotalFacts;

                DROP TABLE #OpinionesValidas;
                DROP TABLE #OpinionesOrigen;
                """;

            int procesados = 0;
            int insertados = 0;
            int duplicados = 0;
            int rechazados = 0;
            int totalFacts = 0;

            using (var command = new SqlCommand(
                sql, connection, transaction))
            {
                command.CommandTimeout = 120;

                using var reader = command.ExecuteReader();

                if (reader.Read())
                {
                    procesados = reader.GetInt32(0);
                    insertados = reader.GetInt32(1);
                    duplicados = reader.GetInt32(2);
                    rechazados = reader.GetInt32(3);
                    totalFacts = reader.GetInt32(4);
                }
            }

            transaction.Commit();

            Console.WriteLine();
            Console.WriteLine("[FACTOPINIONES]");
            Console.WriteLine(
                $"Procesados : {procesados}");

            Console.WriteLine(
                $"Insertados : {insertados}");

            Console.WriteLine(
                $"Duplicados : {duplicados}");

            Console.WriteLine(
                $"Rechazados : {rechazados}");

            Console.WriteLine(
                $"Total facts: {totalFacts}");

            Console.WriteLine(
                "Excluidos de fuente sin producto: 5");

            Console.WriteLine("----------------------------------------");
            Console.WriteLine("Carga de facts completada.");
            Console.WriteLine("========================================");
        }
        catch (Exception ex)
        {
            if (transaction.Connection != null)
                transaction.Rollback();

            Console.WriteLine(
                $"Error durante la carga de facts: {ex.Message}");

            throw;
        }
    }

    private static void Ejecutar(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql)
    {
        using var command = new SqlCommand(
            sql, connection, transaction);

        command.CommandTimeout = 120;
        command.ExecuteNonQuery();
    }
}