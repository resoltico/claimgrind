// Lists what the identity provider of an evaluation stack recorded: sign-ins, sign-outs, changed and
// removed factors, lockouts and operator changes, oldest first, in UTC.
//
// It reads the provider's database inside its own container, in a session that PostgreSQL keeps from
// writing. It needs no administration client, so the provider records nothing about the reading.
//
// Usage: node deployment/list-identity-events.mjs CONFIG [--user NAME] [--since TIME] [--until TIME]
//          [--limit COUNT]
import { spawn } from "node:child_process";
import path from "node:path";
import { realmName } from "./identity-realm.mjs";

const usage = `Usage: node deployment/list-identity-events.mjs CONFIG [--user NAME] [--since TIME] [--until TIME] [--limit COUNT]
  NAME is a person's user name, or their number at the provider if they were deleted.
  TIME is UTC, such as 2026-12-31 or 2026-12-31T18:30:00Z; both ends are included.
  COUNT is 1 to 10000 and 200 if left out. The newest events are listed.`;

// Keycloak's own tables, as its pinned release writes them.
const expectedColumns = {
  realm: {
    id: "character varying",
    name: "character varying",
    events_enabled: "boolean",
    admin_events_enabled: "boolean",
  },
  user_entity: {
    id: "character varying",
    realm_id: "character varying",
    username: "character varying",
  },
  event_entity: {
    id: "character varying",
    realm_id: "character varying",
    event_time: "bigint",
    type: "character varying",
    user_id: "character varying",
    client_id: "character varying",
    session_id: "character varying",
    ip_address: "character varying",
    error: "character varying",
    details_json: "character varying",
    details_json_long_value: "text",
  },
  admin_event_entity: {
    id: "character varying",
    realm_id: "character varying",
    admin_event_time: "bigint",
    operation_type: "character varying",
    resource_type: "character varying",
    resource_path: "character varying",
    auth_realm_id: "character varying",
    auth_client_id: "character varying",
    auth_user_id: "character varying",
    ip_address: "character varying",
    error: "character varying",
  },
};

const statementTimeoutMilliseconds = 30_000;

const refuse = (message, status = 1) => {
  console.error(message);
  process.exit(status);
};

const instant = (text, endOfDay) => {
  const match = /^(\d{4}-\d{2}-\d{2})(T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,3})?)?Z)?$/u.exec(text);
  const time = match && Date.parse(match[2] ? text : `${text}T00:00:00Z`);
  // Date.parse accepts a day that its month does not have.
  if (!match || Number.isNaN(time) || !new Date(time).toISOString().startsWith(match[1])) {
    refuse(`Not a UTC time: ${JSON.stringify(text)}.\n${usage}`, 2);
  }
  return match[2] || !endOfDay ? time : time + 86_400_000 - 1;
};

const readArguments = ([configuration, ...rest]) => {
  const given = {};
  for (let index = 0; index < rest.length; index += 2) {
    const name = /^--(user|since|until|limit)$/u.exec(rest[index])?.[1];
    if (name === undefined || rest[index + 1] === undefined || name in given) refuse(usage, 2);
    given[name] = rest[index + 1];
  }
  if (configuration === undefined || configuration.startsWith("--")) refuse(usage, 2);
  const limit = given.limit ?? "200";
  if (!/^[1-9][0-9]{0,4}$/u.test(limit) || Number(limit) > 10_000) refuse(usage, 2);
  if (given.user === "" || given.user?.includes("\0")) refuse(usage, 2);
  return {
    configuration,
    user: given.user,
    since: given.since === undefined ? 0 : instant(given.since, false),
    until: given.until === undefined ? Number.MAX_SAFE_INTEGER : instant(given.until, true),
    limit: Number(limit),
  };
};

const chosen = readArguments(process.argv.slice(2));

// Runs statements in one read-only session and answers the JSON value of every row. Values reach the
// statements as bound parameters only.
const query = (statements, values) =>
  new Promise((resolve, reject) => {
    const compose = path.join(import.meta.dirname, "compose.yaml");
    const settings = [
      "default_transaction_read_only=on",
      `statement_timeout=${statementTimeoutMilliseconds}`,
      // The administrator's own rights end here: this role reads and does nothing else.
      "role=pg_read_all_data",
    ];
    const child = spawn(
      "docker",
      [
        ...["compose", "--env-file", path.join(chosen.configuration, "compose.env"), "-f", compose],
        ...["exec", "-T", "-e", `PGOPTIONS=${settings.map((value) => `-c ${value}`).join(" ")}`],
        ...["identity-db", "psql", "-XqAt", "-v", "ON_ERROR_STOP=1"],
        ...["-h", "/var/run/postgresql", "-U", "postgres", "-d", "keycloak"],
        ...Object.entries(values).flatMap(([name, value]) => ["-v", `${name}=${value}`]),
      ],
      { stdio: ["pipe", "pipe", "pipe"] },
    );
    const output = [];
    let problem = "";
    child.stdout.on("data", (part) => output.push(part));
    child.stderr.on("data", (part) => {
      problem += part;
    });
    child.stdin.on("error", () => {});
    child.stdin.end(statements);
    child.on("error", reject);
    child.on("close", (status) => {
      if (status !== 0) {
        reject(new Error(`The identity database did not answer (${status}).\n${problem.trim()}`));
        return;
      }
      const lines = Buffer.concat(output).toString("utf8").split("\n");
      resolve(lines.filter((line) => line !== "").map((line) => JSON.parse(line)));
    });
  });

const checkTables = async () => {
  const found = await query(
    `SELECT json_build_array(table_name, column_name, data_type)
     FROM information_schema.columns WHERE table_schema = 'public'
       AND table_name IN (${Object.keys(expectedColumns)
         .map((name) => `'${name}'`)
         .join(", ")});\n`,
    {},
  );
  const types = new Map(found.map(([table, column, type]) => [`${table}.${column}`, type]));
  const wrong = Object.entries(expectedColumns).flatMap(([table, columns]) =>
    Object.entries(columns)
      .filter(([column, type]) => types.get(`${table}.${column}`) !== type)
      .map(([column]) => `${table}.${column}`),
  );
  if (wrong.length > 0) {
    throw new Error(
      `The provider's tables are not as this command knows them, so nothing is listed. Missing or changed: ${wrong.join(", ")}.`,
    );
  }
};

const readRealm = async () => {
  const [realm] = await query(
    `SELECT json_build_object('id', id, 'signIns', events_enabled, 'operators', admin_events_enabled)
     FROM realm WHERE name = $1 \\bind :realm \\g\n`,
    { realm: realmName },
  );
  if (realm === undefined) throw new Error(`The provider has no realm ${realmName}.`);
  return realm;
};

// The person's number at the provider. A deleted one is known only by it.
const readPerson = async (realm) => {
  const [person] = await query(
    `SELECT to_json(person) FROM (
       SELECT id AS person, 1 AS rank FROM user_entity WHERE realm_id = $1 AND username = lower($2)
       UNION ALL SELECT user_id, 2 FROM event_entity WHERE realm_id = $1 AND user_id = $2
       UNION ALL SELECT $2, 3 FROM admin_event_entity
         WHERE realm_id = $1 AND split_part(resource_path, '/', 1) = 'users'
           AND split_part(resource_path, '/', 2) = $2
       ORDER BY rank LIMIT 1) AS found \\bind :realm :person \\g\n`,
    { realm: realm.id, person: chosen.user },
  );
  if (person === undefined) {
    throw new Error(
      "The realm has nobody with that user name. For a deleted person, give their number at the provider, which an earlier listing shows.",
    );
  }
  return person;
};

// The newest events of both kinds, one more than asked for, so that a cut is noticed.
const readEvents = (realm, person) =>
  query(
    `WITH listed AS (
       (SELECT event_time AS at, id, type AS what, user_id AS subject, NULL AS operator,
          NULL AS operator_realm, NULL AS operator_client, NULL AS changed, client_id AS client,
          session_id AS session, ip_address AS address, error,
          coalesce(details_json_long_value, details_json) AS details
        FROM event_entity
        WHERE realm_id = $1 AND event_time BETWEEN $2::bigint AND $3::bigint
          AND ($5 = '' OR user_id = $5)
        ORDER BY event_time DESC, id DESC LIMIT $4::int)
       UNION ALL
       (SELECT admin_event_time, id, concat('OPERATOR_', operation_type, '_', resource_type),
          CASE WHEN split_part(resource_path, '/', 1) = 'users'
            THEN split_part(resource_path, '/', 2) END,
          auth_user_id, auth_realm_id, auth_client_id, resource_path, NULL, NULL, ip_address, error,
          NULL
        FROM admin_event_entity
        WHERE realm_id = $1 AND admin_event_time BETWEEN $2::bigint AND $3::bigint
          AND ($5 = '' OR auth_user_id = $5 OR (split_part(resource_path, '/', 1) = 'users'
            AND split_part(resource_path, '/', 2) = $5))
        ORDER BY admin_event_time DESC, id DESC LIMIT $4::int)
       ORDER BY at DESC, id DESC LIMIT $4::int)
     SELECT json_build_object('at', at, 'what', what, 'name', person.username, 'person', subject,
       'operatorName', operator.username, 'operator', listed.operator,
       'operatorClient', operator_client, 'changed', changed, 'client', client, 'session', session,
       'address', address, 'error', error, 'details', details)
     FROM listed
     LEFT JOIN user_entity AS person ON person.realm_id = $1 AND person.id = subject
     LEFT JOIN user_entity AS operator
       ON operator.realm_id = operator_realm AND operator.id = listed.operator
     ORDER BY at, listed.id \\bind :realm :since :until :rows :person \\g\n`,
    {
      realm: realm.id,
      since: chosen.since,
      until: chosen.until,
      rows: chosen.limit + 1,
      person: person ?? "",
    },
  );

// People choose some of these values. Nothing in them may move the cursor, start a line or reorder text.
const quoted = (value) =>
  JSON.stringify(String(value)).replaceAll(
    /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/gu,
    (character) => `\\u{${character.codePointAt(0).toString(16)}}`,
  );

const line = ({ at, what, details, ...known }) => {
  // The event's own columns win over a detail of the same name.
  const values = { ...known, ...(details === null ? {} : JSON.parse(details)), ...known };
  return [
    new Date(at).toISOString(),
    /^[A-Z_]+$/u.test(what) ? what : quoted(what),
    ...Object.entries(values)
      .filter(([, value]) => value !== null)
      .map(
        ([name, value]) => `${/^[A-Za-z_]+$/u.test(name) ? name : quoted(name)}=${quoted(value)}`,
      ),
  ].join(" ");
};

try {
  await checkTables();
  const realm = await readRealm();
  if (!realm.signIns) console.error("The provider does not record sign-in events: they are off.");
  if (!realm.operators)
    console.error("The provider does not record operator changes: they are off.");
  const person = chosen.user === undefined ? undefined : await readPerson(realm);
  const events = await readEvents(realm, person);
  const cut = events.length > chosen.limit;
  const shown = cut ? events.slice(1) : events;
  if (shown.length > 0) process.stdout.write(`${shown.map(line).join("\n")}\n`);
  if (shown.length === 0) console.error("No recorded event matches.");
  if (cut) {
    console.error(
      `Only the newest ${chosen.limit} events are listed; there are older ones. To go on, repeat with --until ${new Date(shown[0].at).toISOString()}, which lists events of that moment again.`,
    );
  }
} catch (error) {
  refuse(error.message);
}
