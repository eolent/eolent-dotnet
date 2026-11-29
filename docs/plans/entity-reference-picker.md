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
| A | A `ref=<Entity>` field option; the generated list endpoint gains a text search over the entity's display field; the generated page uses `EntityPicker` for the field | The picker works for any number of records, which is why the kit has `EntityPicker` and not a select; one convention for every generated entity | Two changes in the generator (backend list, page); the list gains `q`, which the spec already defines |
| B | `ref=<Entity>` and a picker that filters the first 200 records on the client | One change, no backend | Hides record 201 onwards: the exact defect that made the kit replace its select of "the first 200" (open question 32 of the memberships screen) |
| C | Generate nothing; document how to write a picker by hand with `EntityPicker`, using the Parties wrapper as the model | No generator change | The first-hour tutorial still ends with a UUID to paste |

**Recommendation: A**, in three pull requests, so each is small and reviewable:

1. **Search on the generated list.** The hub already decides this (`spec/api-conventions.md`, section 5): a list operation accepts the free-text parameter `q` where it declares `x-eolent-searchable: true`, and answers any other use of `q` with a validation error. The kernel implements both (`ListQuerySpec.Searchable`, `ListRequest.Search`, the OpenAPI extension, and a cursor that is bound to the search text), and Parties, Identity, Tenants and Invoicing already use it. So no hub change is needed. The generated list gets `Searchable = true` in its `Spec` and the description "q searches by <display field>"; with `q` the endpoint answers one page without `nextCursor`, as the Parties list of people does, from the store's `SearchAsync` (it exists: bounded by the limit, ordered by the display field). The service's own `SearchAsync` returns the small lookup record, not the full entity the list response shows, so the service gets one new method that passes the store's rows through. The change reaches the endpoint, the service, their generated tests and the OpenAPI/conformance output; the store interface does not change. **Open inside this step:** the generated `SearchAsync` is a plain `Contains`, so on PostgreSQL it is case-sensitive and typing `tick` does not find `Ticket 1`. A picker needs it case-insensitive; the step decides how (compare lower-cased text on both sides, which EF translates for PostgreSQL and SQLite) and adds a store test with a mixed-case value.
2. **`ref=` and the picker.** `--field ticketId:guid:required:ref=Ticket`: the field stays a `Guid` in the backend; the page gets a picker wrapper per referenced entity (search through the list, read through the get by id), the field's label, the "find a ticket" and "more" texts in English and Czech (see D1), a required rule, and a test that chooses a record and sends its id. The referenced entity must be in the same module (another module is reached through its `Contracts` only, ADR 0009) and must already have its generated screens, because the wrapper needs its route, plural, id parameter and display field; the generator reads them from the target's generated page and fails with a clear message if they are not there. An existing field cannot be turned into a reference by running the command again (`entity add` does not edit an existing entity's fields); that is stated in the message.
3. **The browser proof** creates a comment through the picker (the tutorial's step 5 says creating a comment in the browser is not run today) and the detail shows the ticket's name instead of its id.

## Not in this plan

- A picker for an entity of another module, or of the platform (a user, a role): the platform screens have their own.
- A foreign key constraint in the database for the field: the model today keeps ids as plain columns, and this plan does not change that.
- Showing the referenced record's name in the list column (the detail view is step 3's; the list column needs a batch read and is its own question).

## Decisions for David

1. A, B or C. Chosen 2026-11-29: A.
2. Settled 2026-11-29: the parameter is `q` and needs no hub change (see step 1).
