(() => {
  const $ = (s) => document.querySelector(s);
  const all = (s) => Array.from(document.querySelectorAll(s));
  const root = document.documentElement;
  const nav = all("nav a");
  const steps = all(".step");
  const pages = all(".page");
  const paths = new Map(all("[data-flow]").map(el => {
    el.hash = "#" + el.dataset.path;
    return [el.hash, el];
  }));
  const byId = new Map(steps.map(el => [el.id.slice(5), el]));
  const stepIds = [...byId.keys()];
  const inputs = [$("#filter"), $("#mode"), $("#group")];
  const normalize = value => value.normalize("NFKC").toLowerCase();
  const search = new Map(steps.map(el => [el, normalize(el.textContent)]));
  const scheme = window.matchMedia("(prefers-color-scheme: dark)");
  let scope = null;
  let name = "";
  let manual = false;

  function theme(dark) {
    root.dataset.theme = dark ? "dark" : "light";
    $("#theme").setAttribute("aria-pressed", String(dark));
  }
  theme(scheme.matches);
  scheme.addEventListener("change", e => { if (!manual) theme(e.matches); });
  $("#theme").onclick = () => {
    manual = true;
    theme(root.dataset.theme !== "dark");
  };
  $("#print").onclick = () => window.print();

  function focusStep(el) {
    el.setAttribute("tabindex", "-1");
    el.focus({preventScroll: true});
    el.scrollIntoView({block: "start"});
  }

  function filter() {
    const [value, mode, group] = inputs.map(el => el.value);
    const terms = normalize(value.trim()).split(/\s+/);
    const selected = scope || stepIds;
    $("#chain").replaceChildren();
    let count = 0;
    for (const el of steps) el.hidden = true;
    for (const id of selected) {
      const el = byId.get(id);
      if ((mode && el.dataset.mode !== mode) || (group && el.dataset.group !== group)
        || !terms.every(t => search.get(el).includes(t))) continue;
      el.hidden = false;
      el.style.order = String(count++);
      if (scope) {
        const btn = document.createElement("button");
        btn.className = "chip";
        btn.textContent = el.querySelector(".number").textContent + " " + el.querySelector("h2").textContent;
        btn.onclick = () => focusStep(el);
        $("#chain").append(btn);
      }
    }
    $("#empty").hidden = count > 0;
    $("#count").textContent = (name || "全工程") + "　" + count + " / " + steps.length + " 件";
    $("#clear").disabled = !scope && !value && !mode && !group;
  }

  function show() {
    const hash = location.hash;
    const path = paths.get(hash);
    const step = hash.startsWith("#step-") ? byId.get(hash.slice(6)) : undefined;
    if (hash === "#main") {
      $("#main").focus();
      return;
    }
    const pageId = (path || step) ? "steps" : pages.find(p => "#" + p.id === hash)?.id || "map";
    for (const page of pages) page.hidden = page.id !== pageId;
    for (const a of nav) {
      if (a.hash === "#" + pageId) a.setAttribute("aria-current", "page");
      else a.removeAttribute("aria-current");
    }
    if (pageId === "steps") {
      inputs.forEach(el => el.value = "");
      scope = path ? path.dataset.flow.split(",") : (step ? [hash.slice(6)] : null);
      name = path ? path.dataset.name : (step ? "選択した工程" : "");
      filter();
    }
    const selected = $('nav a[aria-current="page"]');
    document.title = selected.getAttribute("aria-label") + " | AIとデータの流れ | DSE Growth Loop";
    if (root.classList.contains("js")) {
      $("#main").focus({preventScroll: true});
      window.scrollTo(0, 0);
    }
    root.classList.add("js");
  }

  $("#clear").onclick = () => {
    if (location.hash !== "#steps") location.hash = "steps";
    else { inputs.forEach(el => el.value = ""); filter(); $("#filter").focus(); }
  };
  inputs.forEach(el => el.addEventListener("input", filter));
  // Let the browser keep native history, keyboard navigation and shareable fragments.
  window.addEventListener("hashchange", show);
  for (const link of all('a[href^="#"]')) {
    link.addEventListener("click", () => { if (link.hash === location.hash) show(); });
  }
  show();
})();
