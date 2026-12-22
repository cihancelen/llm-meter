using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmMeter.Gateway.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeveralInstances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "budget_holds",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    instance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    app_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    feature = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    month = table.Column<DateOnly>(type: "date", nullable: false),
                    amount_usd = table.Column<decimal>(type: "numeric(20,12)", precision: 20, scale: 12, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    reaped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_budget_holds", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "cluster_leases",
                columns: table => new
                {
                    name = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    holder = table.Column<Guid>(type: "uuid", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cluster_leases", x => x.name);
                });

            migrationBuilder.CreateTable(
                name: "config_versions",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_config_versions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "gateway_instances",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_gateway_instances", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "spend_counters",
                columns: table => new
                {
                    app_id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    subject = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    period = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    period_start = table.Column<DateOnly>(type: "date", nullable: false),
                    spent_usd = table.Column<decimal>(type: "numeric(20,12)", precision: 20, scale: 12, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_spend_counters", x => new { x.app_id, x.scope, x.subject, x.period, x.period_start });
                });

            migrationBuilder.InsertData(
                table: "config_versions",
                columns: new[] { "id", "version" },
                values: new object[] { 1, 0L });

            migrationBuilder.CreateIndex(
                name: "ix_budget_holds_app_id",
                table: "budget_holds",
                column: "app_id");

            // Adds spend to the counters of every scope and period of one request, in the one order that every writer
            // uses, so that two transactions never wait for each other in a circle.
            migrationBuilder.Sql("""
                CREATE FUNCTION meter_add_spend(p_app uuid, p_user text, p_feature text, p_day date, p_month date, p_amount numeric)
                RETURNS void LANGUAGE sql AS $$
                    INSERT INTO spend_counters (app_id, scope, subject, period, period_start, spent_usd)
                    SELECT p_app, k.scope, k.subject, k.period, k.start, p_amount
                    FROM (VALUES
                        (1, 'App', '', 'Daily', p_day), (2, 'App', '', 'Monthly', p_month),
                        (3, 'Feature', p_feature, 'Daily', p_day), (4, 'Feature', p_feature, 'Monthly', p_month),
                        (5, 'User', p_user, 'Daily', p_day), (6, 'User', p_user, 'Monthly', p_month)) AS k(n, scope, subject, period, start)
                    ORDER BY k.n
                    ON CONFLICT (app_id, scope, subject, period, period_start)
                    DO UPDATE SET spent_usd = spend_counters.spent_usd + excluded.spent_usd;
                $$;
                """);

            // Checks every budget that applies to a request and holds its estimate, as one atomic step for all
            // instances. Returns the budget that refuses it, or nothing if it was admitted.
            migrationBuilder.Sql("""
                CREATE FUNCTION meter_reserve(
                    p_hold uuid, p_instance uuid, p_app uuid, p_user text, p_feature text, p_day date, p_month date, p_amount numeric)
                RETURNS TABLE (budget_id uuid, budget_scope text, budget_subject text, budget_period text, budget_limit numeric, spent numeric, reserved numeric)
                LANGUAGE plpgsql AS $$
                DECLARE
                    b record;
                    v_subject text;
                    v_start date;
                    v_spent numeric;
                    v_reserved numeric;
                BEGIN
                    -- For each scope and period, the budget naming the subject wins over the one for everybody. The
                    -- order by scope and period is also the order in which the balances are locked.
                    FOR b IN
                        SELECT DISTINCT ON (x.scope, x.period) x.id, x.scope, x.subject, x.period, x.limit_usd
                        FROM budgets x
                        WHERE x.app_id = p_app
                          AND (x.subject IS NULL OR x.subject = CASE x.scope WHEN 'User' THEN p_user WHEN 'Feature' THEN p_feature END)
                        ORDER BY x.scope, x.period, x.subject IS NULL
                    LOOP
                        v_subject := CASE b.scope WHEN 'User' THEN p_user WHEN 'Feature' THEN p_feature ELSE '' END;
                        v_start := CASE b.period WHEN 'Daily' THEN p_day ELSE p_month END;

                        -- Everyone who checks this balance, on any instance, waits here until the one before has
                        -- committed its hold, so parallel requests cannot all slip past the limit. An advisory lock
                        -- instead of a row lock writes nothing, and only those who reserve take it.
                        PERFORM pg_advisory_xact_lock(hashtextextended(
                            concat_ws('/', 'llm-meter-balance', p_app, b.scope, v_subject, b.period, v_start), 0));

                        -- One statement sees one snapshot, so a settlement that turns a hold into spend in the meantime
                        -- is seen either wholly or not at all.
                        SELECT
                            coalesce((SELECT c.spent_usd FROM spend_counters c
                                      WHERE c.app_id = p_app AND c.scope = b.scope AND c.subject = v_subject
                                        AND c.period = b.period AND c.period_start = v_start), 0),
                            (SELECT coalesce(sum(h.amount_usd), 0) FROM budget_holds h
                             WHERE h.app_id = p_app AND h.reaped_at IS NULL
                               AND (b.scope <> 'User' OR h.user_id = p_user)
                               AND (b.scope <> 'Feature' OR h.feature = p_feature)
                               AND (CASE b.period WHEN 'Daily' THEN h.day ELSE h.month END) = v_start)
                        INTO v_spent, v_reserved;

                        IF v_spent + v_reserved >= b.limit_usd THEN
                            RETURN QUERY SELECT b.id, b.scope::text, b.subject::text, b.period::text, b.limit_usd, v_spent, v_reserved;
                            RETURN;
                        END IF;
                    END LOOP;

                    INSERT INTO budget_holds (id, instance_id, app_id, user_id, feature, day, month, amount_usd, created_at)
                    VALUES (p_hold, p_instance, p_app, p_user, p_feature, p_day, p_month, p_amount, now());
                END
                $$;
                """);

            // Replaces a hold with the real charge. False if there was no hold: it was settled before, or never made.
            migrationBuilder.Sql("""
                CREATE FUNCTION meter_settle(p_hold uuid, p_charge numeric)
                RETURNS boolean LANGUAGE plpgsql AS $$
                DECLARE
                    h budget_holds%ROWTYPE;
                    v_delta numeric;
                BEGIN
                    DELETE FROM budget_holds WHERE id = p_hold RETURNING * INTO h;
                    IF NOT FOUND THEN
                        RETURN false;
                    END IF;

                    -- A reaped hold was charged at its estimate already.
                    v_delta := p_charge - CASE WHEN h.reaped_at IS NULL THEN 0 ELSE h.amount_usd END;
                    IF v_delta <> 0 THEN
                        PERFORM meter_add_spend(h.app_id, h.user_id, h.feature, h.day, h.month, v_delta);
                    END IF;

                    RETURN true;
                END
                $$;
                """);

            // Any change to apps or budgets, from any instance or by hand, tells the other instances to reload them.
            migrationBuilder.Sql("""
                CREATE FUNCTION meter_bump_config_version() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    UPDATE config_versions SET version = version + 1 WHERE id = 1;
                    RETURN NULL;
                END
                $$;

                CREATE TRIGGER apps_changed AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON apps
                    FOR EACH STATEMENT EXECUTE FUNCTION meter_bump_config_version();
                CREATE TRIGGER budgets_changed AFTER INSERT OR UPDATE OR DELETE OR TRUNCATE ON budgets
                    FOR EACH STATEMENT EXECUTE FUNCTION meter_bump_config_version();
                """);

            // Until now, each gateway added up this month's records at startup. The counters start from the same sums.
            migrationBuilder.Sql("""
                INSERT INTO spend_counters (app_id, scope, subject, period, period_start, spent_usd)
                SELECT r.app_id, k.scope, k.subject, k.period, k.start, sum(r.budget_charge_usd)
                FROM usage_records r
                CROSS JOIN LATERAL (VALUES
                    ('App', '', 'Daily', (r.started_at AT TIME ZONE 'UTC')::date),
                    ('App', '', 'Monthly', date_trunc('month', r.started_at AT TIME ZONE 'UTC')::date),
                    ('Feature', coalesce(r.feature, ''), 'Daily', (r.started_at AT TIME ZONE 'UTC')::date),
                    ('Feature', coalesce(r.feature, ''), 'Monthly', date_trunc('month', r.started_at AT TIME ZONE 'UTC')::date),
                    ('User', coalesce(r.user_id, ''), 'Daily', (r.started_at AT TIME ZONE 'UTC')::date),
                    ('User', coalesce(r.user_id, ''), 'Monthly', date_trunc('month', r.started_at AT TIME ZONE 'UTC')::date)) AS k(scope, subject, period, start)
                WHERE r.started_at >= date_trunc('month', now() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC' AND r.budget_charge_usd > 0
                GROUP BY r.app_id, k.scope, k.subject, k.period, k.start;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER apps_changed ON apps;
                DROP TRIGGER budgets_changed ON budgets;
                DROP FUNCTION meter_bump_config_version();
                DROP FUNCTION meter_settle(uuid, numeric);
                DROP FUNCTION meter_reserve(uuid, uuid, uuid, text, text, date, date, numeric);
                DROP FUNCTION meter_add_spend(uuid, text, text, date, date, numeric);
                """);

            migrationBuilder.DropTable(
                name: "budget_holds");

            migrationBuilder.DropTable(
                name: "cluster_leases");

            migrationBuilder.DropTable(
                name: "config_versions");

            migrationBuilder.DropTable(
                name: "gateway_instances");

            migrationBuilder.DropTable(
                name: "spend_counters");
        }
    }
}
