# Plan: a picker for a field that holds another entity's id (dry run D2)

Status: proposed 2026-11-29. Found by the agent dry run of the stranger test (#135, D2): the generated Comment form has a bare "Ticket id" text field, so a reader pastes a UUID. `eolent entity add Comment --field ticketId:guid:required --ui` is the natural command for "a comment belongs to a ticket", and the screen it generates is not usable by a person.

## What exists

- The frontend kit has `EntityPicker` (`@eolent/shell/forms`): one combobox, typing asks `search(query)` for the first matches, `read(id)` names the chosen record even when the search no longer finds it. The Parties and Invoicing screens use it, each with a hand-written wrapper (`packages/parties/src/pickers.tsx`).
- The generated page renders every field through `Fields` from a `FieldSpec`; a `guid` field is a text box with a format rule (`format: "guid"`).
- The generated list endpoint pages by keyset (`limit`, `cursor`) and **has no search or filter parameter**, so a picker built on it could only filter the first page on the client.
- `--field name:type[:option]...` has no option that says "this id points at that entity".

## Options

| | What | For | Against |
|---|---|---|---|
| A | A `ref=<Entity>` field option; the generated list endpoint gains a text search over the entity's display field; the generated page uses `EntityPicker` for the field | The picker works for any number of records, which is why the kit has `EntityPicker` and not a select; one convention for every generated entity | Two changes in the generator (backend list, page); the search parameter is a contract decision |
| B | `ref=<Entity>` and a picker that filters the first 200 records on the client | One change, no backend | Hides record 201 onwards: the exact defect that made the kit replace its select of "the first 200" (open question 32 of the memberships screen) |
| C | Generate nothing; document how to write a picker by hand with `EntityPicker`, using the Parties wrapper as the model | No generator change | The first-hour tutorial still ends with a UUID to paste |

**Recommendation: A**, in three pull requests, so each is small and reviewable:

1. **Search on the generated list.** A query parameter on the list of a generated entity that matches the display field (case-insensitive, contains), in the endpoint, the service, the store, the manifest and the generated tests. **The name and rules of the parameter must follow the hub's API conventions (`spec/`, filtering); this plan has not read them, and they decide it.** If the conventions have nothing on filtering, the first step is a hub change, not a guess here.
2. **`ref=` and the picker.** `--field ticketId:guid:required:ref=Ticket`: the field stays a `Guid` in the backend; the page gets a picker wrapper per referenced entity (search through the list, read through the get by id), the field's label, the "find a ticket" and "more" texts in English and Czech (see D1), a required rule, and a test that chooses a record and sends its id. The referenced entity must be in the same module (another module is reached through its `Contracts` only, ADR 0009) and must already have its generated screens, because the wrapper needs its route, plural, id parameter and display field; the generator reads them from the target's generated page and fails with a clear message if they are not there. An existing field cannot be turned into a reference by running the command again (`entity add` does not edit an existing entity's fields); that is stated in the message.
3. **The browser proof** creates a comment through the picker (the tutorial's step 5 says creating a comment in the browser is not run today) and the detail shows the ticket's name instead of its id.

## Not in this plan

- A picker for an entity of another module, or of the platform (a user, a role): the platform screens have their own.
- A foreign key constraint in the database for the field: the model today keeps ids as plain columns, and this plan does not change that.
- Showing the referenced record's name in the list column (the detail view is step 3's; the list column needs a batch read and is its own question).

## Decisions for David

1. A, B or C. Recommended: A.
2. If A: whether the search parameter is decided here or waits for a hub change (it depends on what the API conventions say).
