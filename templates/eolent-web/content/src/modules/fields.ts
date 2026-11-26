import { booleanOrNull, integerOrNull, numberOrNull } from "@eolent/shell/forms";
import type { Values } from "@eolent/shell/forms";

// How the text of a form field becomes the JSON value the API wants, and how a value of the API becomes the text of a field. The generated pages (`eolent entity add --ui`) use these; edit them freely.

/** Turns the text of a field into the value of the request body. */
export type Converter = (text: string) => unknown;

/** Text: an empty field is `null` (the backend says whether it is required). */
export const asText: Converter = (text) => (text.trim() === "" ? null : text.trim());

/** A whole number as a JSON number; text that is not a number is sent as it is, so that the backend refuses it with its own message. */
export const asInteger: Converter = (text) => integerOrNull(text);

/** A number (a decimal) as a JSON number. */
export const asNumber: Converter = (text) => numberOrNull(text);

/** A checkbox as a JSON boolean. */
export const asBoolean: Converter = (text) => booleanOrNull(text);

/** A `datetime-local` value (`2026-11-26T10:30`, the user's time zone) as an ISO 8601 instant; text that is not a date is sent as it is. */
export const asDateTime: Converter = (text) => {
  const value = text.trim();
  if (value === "") {
    return null;
  }
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : date.toISOString();
};

/** The body of a create: every field, converted. */
export function createBodyOf(values: Values, converters: Readonly<Record<string, Converter>>): Record<string, unknown> {
  return Object.fromEntries(Object.entries(converters).map(([name, convert]) => [name, convert(values[name] ?? "")]));
}

/** The JSON Merge Patch of a change: only the fields whose text differs from the loaded record, converted (an emptied one is `null` and clears the property). */
export function patchBodyOf(
  values: Values,
  original: Values,
  converters: Readonly<Record<string, Converter>>,
): Record<string, unknown> {
  return Object.fromEntries(
    Object.entries(converters)
      .filter(([name]) => (values[name] ?? "").trim() !== (original[name] ?? "").trim())
      .map(([name, convert]) => [name, convert(values[name] ?? "")]),
  );
}

const pad = (n: number): string => String(n).padStart(2, "0");

/** The text of a field for a value of the API: numbers and booleans as text, an instant as a `datetime-local` value in the user's time zone. */
export function textOf(value: unknown, kind: "text" | "datetime" = "text"): string {
  if (value === null || value === undefined) {
    return "";
  }
  if (kind === "datetime" && typeof value === "string") {
    const date = new Date(value);
    return Number.isNaN(date.getTime())
      ? value
      : `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
  }
  return typeof value === "string" ? value : String(value as number | boolean);
}

/** The loaded record as the text of the form's fields. */
export function valuesOfRecord(
  record: object,
  kinds: Readonly<Record<string, "text" | "datetime">>,
): Values {
  const source = record as Readonly<Record<string, unknown>>;
  return Object.fromEntries(Object.entries(kinds).map(([name, kind]) => [name, textOf(source[name], kind)]));
}
