# Tutorial: an order with lines

An order and its lines, saved together: the lines are typed in the order's form, the server computes each amount and the total, and one request stores it all. About fifteen minutes.

It needs Eolent `0.2.0-alpha.21` or later, and an application with a web project: do [Getting started](getting-started.md) first, then `eolent web add` if the application has no `web/` folder yet. The commands run in the application's folder. The contract of the lines is [spec/lines.md](https://github.com/eolent/eolent/blob/main/spec/lines.md).

## 1. The record, then its lines

```bash
eolent module add Sales --entity Product --plural Products --ui \
  --field name:string:required --field price:decimal
eolent entity add Order --module Sales --delete \
  --field title:string:required --field note:string:2000
eolent entity add OrderLine --module Sales --lines-of Order --ui \
  --field description:string:required:200 --field quantity:decimal:required \
  --field unitPrice:decimal:required --field productId:guid:ref=Product \
  --total total=quantity*unitPrice
```

The record comes first, the lines second. `--lines-of Order` makes `OrderLine` the lines of `Order`: it has no permissions, operations or screens of its own, and it is read and changed only with its order. `--total total=quantity*unitPrice` gives each line an `amount` and the order a `total`. Both are written by the server only; a request that sends them is refused.

`--ui` on the lines writes the screens of the order, lines and all, because the order has none yet. If you added the order with `--ui` already, the command leaves your page alone and prints which three files to delete before you run it again. What you changed in them is lost, so keep a copy.

A `ref=` field of a line becomes a picker in the table. Its target has to exist first, with screens.

## 2. The database and the host

```bash
eolent migrations add AddSales
eolent web sync
cd web && npm install && npm run typecheck && npm test
```

Start the host and the web project as in [Getting started](getting-started.md). With `--auth own` the web project also needs a login and `app.MapEolentAccess("sales")`, so that it can ask what the signed-in person may do; both are yours to write, and the application's `docs/agents/web-project.md` says how.

## 3. Type an order without the mouse

1. Open **Orders** and press **New order**.
2. Fill the title, then **Add line**. Type the description, the quantity and the price. **Enter** goes one line down and adds a line on the last one.
3. The amounts and the total follow about half a second after you stop typing. They come from `POST /api/v1/orders/actions/preview`, which computes and stores nothing; the browser computes none of them.
4. **Ctrl+Shift+Backspace** (⌃⇧⌫ on a Mac) removes a line. An _Undo_ stays until you save.
5. **Ctrl+Enter** (⌘⏎) saves.

A refused save names the line and the field, all of them at once, and keeps what you typed. If somebody else saved the same order in the meantime, nothing is overwritten: the form keeps your text and offers to load the current version.

## 4. What the API does

`POST /api/v1/orders` and `PATCH /api/v1/orders/{orderId}` take `lines`, the whole set. A line with an `id` changes that line, a line without one is new, and a line you leave out is deleted. A change without `lines` leaves them as they are.

```json
{ "title": "Autumn order", "lines": [ { "description": "Paper", "quantity": 3, "unitPrice": 69.30 } ] }
```

The answer has the lines with their ids and amounts, and the total. The list of orders has no lines. `GET /api/v1/order-lines?filter[orderId]=...` lists them on their own, for reports.

## What lines do not do

A line has no permissions, owner, delete operation, files, import or lines of its own. A record has one kind of lines. A deployment limits how many lines a record may have (500 by default, 2,000 at most).
