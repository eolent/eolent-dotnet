namespace Eolent.Cli;

// The snippets of the remove action of the generated screens (docs/plans/entity-add-ui.md): each is placed where its marker line is in WebTemplates/page.tsx.txt and test.tsx.txt, and only with --delete.
internal static partial class WebEntityGenerator
{
    internal const string RemovePermission = """

/**
 * The permission that shows the Remove button: the one that gates the DELETE operation of the backend (@Module@.@Plural@.@DeletePermission@). Change it only when the application means the screen and the operation
 * to differ (the operation open to a person for its own rows, the button for whoever moderates), and say so here.
 */
const removePermission = "@Module@.@Plural@.@DeletePermission@";
""";

    internal const string RemovePanel = """
        <@Entity@Remove
          @entity@={@entity@}
          onRemoved={() => {
            props.onChanged();
            props.onClose();
          }}
          onReload={reload}
        />
""";

    internal const string RemoveComponent = """

/** Removes the @entityword@ after a question, for a person who holds the permission in `removePermission`; the request carries the version that person saw (If-Match). */
function @Entity@Remove(props: { readonly @entity@: @Entity@Record; readonly onRemoved: () => void; readonly onReload: () => void }): ReactNode {
  const t = useT();
  const client = useAppClient();
  const change = useChange();
  const [ask, asking] = useAsk();
  return (
    <Allowed permission={removePermission}>
      <div className="flex flex-col gap-3 border-t pt-4">
        {asking}
        <StaleNotice
          stale={change.stale}
          onReload={() => {
            change.clear();
            props.onReload();
          }}
          title={t("@modulekey@.@entitykey@.stale.title")}
          detail={t("@modulekey@.@entitykey@.stale.detail")}
          reloadLabel={t("@modulekey@.@entitykey@.stale.reload")}
        />
        {change.problem === undefined || change.stale ? null : <ProblemAlert problem={change.problem} />}
        <div className="flex justify-end">
          <Button
            variant="destructive"
            disabled={change.pending}
            onClick={() => {
              ask(
                {
                  title: t("@modulekey@.@entitykey@.remove.title"),
                  detail: t("@modulekey@.@entitykey@.remove.detail"),
                  confirmLabel: t("@modulekey@.@entitykey@.remove.confirm"),
                  cancelLabel: t("@modulekey@.@entitykey@.cancel"),
                  destructive: true,
                },
                () => {
                  void change
                    .run(
                      () =>
                        client
                          .delete("/api/v1/@plural@/{@idParam@}", {
                            path: { @idParam@: props.@entity@.id },
                            headers: { "If-Match": ifMatch(props.@entity@) },
                          })
                          .then(() => true as const),
                      { success: t("@modulekey@.@entitykey@.removed") },
                    )
                    .then((done) => {
                      if (done !== undefined) {
                        props.onRemoved();
                      }
                    });
                },
              );
            }}
          >
            {t("@modulekey@.@entitykey@.remove")}
          </Button>
        </div>
      </div>
    </Allowed>
  );
}
""";

    internal const string RemoveTests = """

  it("removes @aentity@ after a question, with the version that was read, and offers the button only to a person who may", async () => {
    const { client, calls } = fakeClient({
      "GET /api/v1/@plural@": list([@entity@]),
      "GET /api/v1/@plural@/{@idParam@}": () => @entity@,
      "DELETE /api/v1/@plural@/{@idParam@}": () => undefined,
    });
    page(client, ["@Module@.@Plural@.Read", "@Module@.@Plural@.@DeletePermission@"]);
    fireEvent.click(await screen.findByRole("link", { name: "@DisplayValue@" }));
    fireEvent.click(await screen.findByRole("button", { name: "Remove" }));
    expect(calls.some((c) => c.method === "DELETE")).toBe(false);
    fireEvent.click(await screen.findByRole("button", { name: "Remove @entityword@" }));
    await waitFor(() => {
      expect(calls.some((c) => c.method === "DELETE")).toBe(true);
    });
    const removal = calls.find((c) => c.method === "DELETE")?.options as { path: Record<string, string>; headers: Record<string, string> };
    expect(removal.path).toEqual({ @idParam@: "r1" });
    expect(removal.headers["If-Match"]).toBe('"v1"');
  });

  it("shows no Remove button to a person without the permission", async () => {
    const { client } = fakeClient({
      "GET /api/v1/@plural@": list([@entity@]),
      "GET /api/v1/@plural@/{@idParam@}": () => @entity@,
    });
    page(client, readAndCreate);
    fireEvent.click(await screen.findByRole("link", { name: "@DisplayValue@" }));
    expect(await screen.findByLabelText(/@DisplayPattern@/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "Remove" })).toBeNull();
  });
""";
}
