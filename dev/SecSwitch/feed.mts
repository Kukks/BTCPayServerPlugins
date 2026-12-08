export const SITE_URL = "https://btcpayserver.github.io/advisories";
export const MAX_FEED_BYTES = 1024 * 1024;

const CORE = "btcpayserver";
const ID = /^[A-Za-z0-9][A-Za-z0-9-]{0,127}$/u;
const IDENTIFIER = /^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/u;
const DATE = /^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$/u;
const VERSION = /^[0-9]{1,10}(?:\.[0-9]{1,10}){1,3}$/u;
const CLAUSE = /^(>=|<=|!=|==|>|<|\^|~)[ \t]*(.+)$/u;
const SEVERITIES = new Set(["low", "medium", "high", "critical"]);
const ENTRY_FIELDS = new Set([
    "id", "identifier", "affectedVersions", "fixedVersion", "severity",
    "title", "summary", "url", "publishedAt", "updatedAt",
]);

export interface Dependency {
    identifier: string;
    condition?: string | null;
}

export interface Advisory {
    id: string;
    identifier: string;
    affectedVersions: string;
    fixedVersion?: string | null;
    severity: string;
    title: string;
    summary?: string;
    url?: string;
    publishedAt: string;
    updatedAt?: string;
    dependencies?: Dependency[];
}

type Version = [number, number, number, number];
type Operator = ">=" | "<=" | ">" | "<" | "!=" | "==" | "^" | "~";
type Clause = { operator: Operator; bound: Version } | { operator: "!" };

function requireValue(condition: unknown, message: string): asserts condition {
    if (!condition) throw new Error(message);
}

function object(value: unknown): Record<string, unknown> {
    requireValue(typeof value === "object" && value !== null && !Array.isArray(value), "expected an object");
    return value as Record<string, unknown>;
}

function parseUniqueJson(source: string): unknown {
    const parsed: unknown = JSON.parse(source);
    const keysByObject: Set<string>[] = [];
    let lastString = "";
    // JSON.parse validates syntax, but drops duplicate properties before returning.
    for (const [token] of source.matchAll(/"(?:[^"\\]|\\.)*"|[{}:]/gsu)) {
        if (token === "{") {
            keysByObject.push(new Set());
        } else if (token === "}") {
            keysByObject.pop();
        } else if (token === ":") {
            const key: string = JSON.parse(lastString);
            const keys = keysByObject.at(-1)!;
            const normalized = key.toLowerCase();
            requireValue(!keys.has(normalized), `Duplicate JSON key ${JSON.stringify(key)}`);
            keys.add(normalized);
        } else {
            lastString = token;
        }
    }
    return parsed;
}

function requiredText(entry: Record<string, unknown>, field: string, pattern?: RegExp): string {
    const value = entry[field];
    requireValue(
        typeof value === "string" && value.trim() && !/[\p{C}\p{Z}]/u.test(value.replaceAll(" ", "")),
        `${field} must be a nonempty printable string`,
    );
    requireValue(!pattern || pattern.test(value), `${field} has an invalid format`);
    return value;
}

function optionalText(entry: Record<string, unknown>, field: string, pattern?: RegExp): string | undefined {
    return Object.hasOwn(entry, field) ? requiredText(entry, field, pattern) : undefined;
}

function parseVersion(value: string): Version {
    requireValue(VERSION.test(value), `Invalid version ${JSON.stringify(value)}`);
    const [major, minor, build = 0, revision = 0] = value.split(".").map(Number);
    const version: Version = [major, minor, build, revision];
    requireValue(version.every((part) => part <= 2_147_483_647), `Invalid version ${JSON.stringify(value)}`);
    return version;
}

function parseCondition(value: string, allowFalseOperand = false): Clause[][] {
    return value.split("||").map((alternative) => alternative.split("&&").map((term) => {
        const expression = term.trim();
        if (allowFalseOperand && expression === "!") return { operator: "!" };
        const match = expression.match(CLAUSE);
        requireValue(match, `Invalid version clause ${JSON.stringify(expression)} in ${JSON.stringify(value)}`);
        return { operator: match[1] as Operator, bound: parseVersion(match[2].trim()) };
    }));
}

function matchesClause(actual: Version, clause: Clause): boolean {
    if (clause.operator === "!") return false;
    const { bound, operator } = clause;
    const firstDifference = actual.findIndex((part, index) => part !== bound[index]);
    const comparison = firstDifference < 0 ? 0 : actual[firstDifference] - bound[firstDifference];
    switch (operator) {
        case ">=": return comparison >= 0;
        case "<=": return comparison <= 0;
        case ">": return comparison > 0;
        case "<": return comparison < 0;
        case "!=": return comparison !== 0;
        case "==": return comparison === 0;
        case "^": return comparison >= 0 && actual[0] === bound[0];
        case "~": return comparison >= 0 && actual[0] === bound[0] && actual[1] === bound[1];
    }
}

function validateDate(value: string): void {
    const date = new Date(value);
    requireValue(
        !value.startsWith("0000") && Number.isFinite(date.valueOf()) && date.toISOString() === value.replace("Z", ".000Z"),
        `Invalid UTC date ${JSON.stringify(value)}`,
    );
}

export function httpsUrl(value: string): URL {
    const authority = /^https:\/\/([^/?#]+)/iu.exec(value)?.[1];
    const url = URL.parse(value);
    requireValue(authority && !authority.includes("@") && !/[\s\\]/u.test(value) && url?.hostname,
        `Invalid HTTPS URL ${JSON.stringify(value)}`);
    return url;
}

function validateDependency(raw: unknown, target: string): Dependency {
    const entry = Object.fromEntries(Object.entries(object(raw)).map(([key, value]) => [key.toLowerCase(), value]));
    requireValue(Object.keys(entry).every((key) => key === "identifier" || key === "condition"),
        "expected identifier and optional condition");
    const identifier = requiredText(entry, "identifier", IDENTIFIER);
    requireValue(identifier.toLowerCase() !== target.toLowerCase(), "an advisory cannot depend on its own target");
    const { condition } = entry;
    requireValue(condition === undefined || condition === null || typeof condition === "string",
        "condition must be a string or null");
    if (condition?.trim()) parseCondition(condition, true);
    return condition === undefined ? { identifier } : { identifier, condition };
}

function validateEntry(raw: unknown, conditional: boolean): Advisory {
    const entry = object(raw);
    const keys = Object.keys(entry);
    requireValue(!keys.some((key) => key.toLowerCase() === "requires"),
        "replace requires with dependencies: [{ identifier, condition }]");
    const dependenciesKey = keys.find((key) => key.toLowerCase() === "dependencies");
    requireValue(conditional || !dependenciesKey, "direct advisories cannot declare dependencies");
    const unexpected = keys.filter((key) => !ENTRY_FIELDS.has(key) && key !== dependenciesKey).sort();
    requireValue(unexpected.length === 0, `unexpected fields ${JSON.stringify(unexpected)}`);

    const advisory: Advisory = {
        id: requiredText(entry, "id", ID),
        identifier: requiredText(entry, "identifier", IDENTIFIER),
        affectedVersions: requiredText(entry, "affectedVersions"),
        severity: requiredText(entry, "severity"),
        title: requiredText(entry, "title"),
        publishedAt: requiredText(entry, "publishedAt", DATE),
        updatedAt: optionalText(entry, "updatedAt", DATE),
        summary: optionalText(entry, "summary"),
        url: optionalText(entry, "url"),
    };
    const condition = parseCondition(advisory.affectedVersions);
    requireValue(SEVERITIES.has(advisory.severity), "invalid severity");
    validateDate(advisory.publishedAt);
    if (advisory.updatedAt) {
        validateDate(advisory.updatedAt);
        requireValue(advisory.updatedAt >= advisory.publishedAt, "updatedAt precedes publishedAt");
    }
    if (advisory.url) httpsUrl(advisory.url);
    if (entry.fixedVersion !== undefined && entry.fixedVersion !== null) {
        advisory.fixedVersion = requiredText(entry, "fixedVersion");
        const fixed = parseVersion(advisory.fixedVersion);
        requireValue(!condition.some((group) => group.every((clause) => matchesClause(fixed, clause))),
            "fixedVersion is within affectedVersions");
    }
    if (conditional) {
        requireValue(advisory.identifier.toLowerCase() !== CORE, "a conditional advisory target must be a plugin");
        const dependencies = dependenciesKey && entry[dependenciesKey];
        requireValue(Array.isArray(dependencies) && dependencies.length > 0, "dependencies must be a nonempty array");
        advisory.dependencies = dependencies.map((dependency, index) => {
            try {
                return validateDependency(dependency, advisory.identifier);
            } catch (error) {
                throw new Error(`dependencies[${index}]: ${(error as Error).message}`, { cause: error });
            }
        });
    }
    return advisory;
}

export function changedAt(advisory: Advisory): string {
    return advisory.updatedAt ?? advisory.publishedAt;
}

function descending(left: string, right: string): number {
    return left === right ? 0 : left > right ? -1 : 1;
}

export function parseFeed(raw: Uint8Array): Advisory[] {
    requireValue(raw.length <= MAX_FEED_BYTES, "advisories.json exceeds the SecSwitch 1 MiB limit");
    const source = object(parseUniqueJson(new TextDecoder("utf-8", { fatal: true, ignoreBOM: true }).decode(raw)));
    requireValue(Object.keys(source).every((key) => key === "advisories" || key === "conditionalAdvisories"),
        "expected a feed with advisories and optional conditionalAdvisories");
    const ids = new Set<string>();
    const entries: Advisory[] = [];
    for (const key of ["advisories", "conditionalAdvisories"]) {
        const conditional = key === "conditionalAdvisories";
        const group = conditional && !Object.hasOwn(source, key) ? [] : source[key];
        requireValue(Array.isArray(group), `${key} must be an array`);
        for (const [index, value] of group.entries()) {
            try {
                const advisory = validateEntry(value, conditional);
                const id = advisory.id.toLowerCase();
                requireValue(!ids.has(id), `duplicate advisory id ${JSON.stringify(advisory.id)}`);
                ids.add(id);
                entries.push(advisory);
            } catch (error) {
                throw new Error(`${key}[${index}]: ${(error as Error).message}`, { cause: error });
            }
        }
    }
    return entries.sort((left, right) => descending(changedAt(left), changedAt(right)) || descending(left.id, right.id));
}
