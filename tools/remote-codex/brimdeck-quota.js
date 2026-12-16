// Paste into BrimDeck > Quotas and usage > Custom. Set the site to the server's
// local SSH tunnel, e.g. http://127.0.0.1:18234. No API key is needed.
async function fetchUsage(ctx) {
  const response = await ctx.http.get(ctx.site + "/v1/snapshot?ids=");
  if (response.status !== 200) throw new Error("Linux collector: HTTP " + response.status);
  const snapshot = response.json();
  if (snapshot.protocolVersion !== 1) throw new Error("Unsupported collector protocol");
  const quota = snapshot.quota;
  if (!quota || quota.error || !quota.windows || quota.windows.length === 0)
    throw new Error(quota && quota.error || "Linux Codex quota unavailable");
  return quota.windows.map(window => {
    const reset = window.resetAt ? new Date(window.resetAt) : null;
    const pad = value => String(value).padStart(2, "0");
    const resetText = reset && !isNaN(reset.getTime())
      ? pad(reset.getMonth() + 1) + "-" + pad(reset.getDate()) + " " + pad(reset.getHours()) + ":" + pad(reset.getMinutes()) : "";
    return { title: window.label, percent: window.usedPercent,
      value: window.usedPercent.toFixed(1) + "%", suffix: "已用", resetAt: resetText };
  });
}
