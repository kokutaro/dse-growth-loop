"""Render the self-contained, offline Japanese AI guide. No API or application data is read."""
import argparse
import json
from html import escape
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DOC = ROOT / "docs/diagrams"
ASSETS = Path(__file__).resolve().parent / "ai-guide"
DATA = json.loads((DOC / "ai-guide.json").read_text(encoding="utf-8"))
ROUTES = {r["id"]: r for r in DATA["routes"]}
NUMBERS = {key: f"{i:02}" for i, key in enumerate(ROUTES, 1)}
MODEL = DATA["model"]
SAMPLE = DATA["sample"]
PROOF = "../validation-results/20261227-openai-local/workbook-batches.md"
NAV = [("map", "map", "全体図"), ("example", "file", "Excel と相談の実例"),
       ("roles", "people", "誰に見えるか"), ("storage", "db", "保存先"),
       ("history", "chart", "実行履歴"), ("steps", "layers", "全工程を調べる")]
ICONS = {
    "file": "M14 2H5v20h14V7z M14 2v5h5 M8 12h8M8 16h6",
    "people": "M3 20v-2a4 4 0 0 1 4-4h4a4 4 0 0 1 4 4v2 M9 4a3.5 3.5 0 1 1 0 7 3.5 3.5 0 1 1 0-7 M16 4.5a3.5 3.5 0 0 1 0 6.5 M18 14a4 4 0 0 1 3 4v2",
    "chat": "M20 13a4 4 0 0 1-4 4H9l-6 4V7a4 4 0 0 1 4-4h9a4 4 0 0 1 4 4z M7 8h9M7 12h6",
    "book": "M12 6Q8 3 2 5v14q6-2 10 1 4-3 10-1V5Q16 3 12 6v14",
    "chart": "M4 3v17h17 M8 16v-3M13 16V9M18 16V5",
    "search": "M18 10a7.5 7.5 0 1 1-15 0 7.5 7.5 0 0 1 15 0 M16 16l5 5",
    "layers": "M2 7l10-5 10 5-10 5z M2 12l10 5 10-5 M2 17l10 5 10-5",
    "flask": "M9 2h6M10 2v7L3 19q-1 2 2 2h14q3 0 2-2L14 9V2 M7 14h10",
    "map": "M3 3h6v6H3z M15 15h6v6h-6z M9 6h6a3 3 0 0 1 0 6H9a3 3 0 0 0 0 6h6",
    "db": "M3 6a9 3.5 0 1 0 18 0 9 3.5 0 1 0-18 0 M3 6v12a9 3.5 0 0 0 18 0V6 M3 12a9 3.5 0 0 0 18 0",
    "moon": "M21 14A9.5 9.5 0 0 1 10 3a9.5 9.5 0 1 0 11 11z",
    "sun": "M17 12a5 5 0 1 1-10 0 5 5 0 1 1 10 0 M12 2v2M12 20v2M2 12h2M20 12h2M5 5l1.5 1.5M17.5 17.5 19 19M19 5l-1.5 1.5M6.5 17.5 5 19",
    "print": "M6 9V3h12v6M6 17H3V9h18v8h-3 M6 14h12v7H6z M17 11.5h1",
    "right": "M3 12h17M14 6l6 6-6 6",
    "go": "M9 5l7 7-7 7",
    "check": "M4 12l5 5L20 6",
    "lock": "M5 10h14v11H5z M8 10V7a4 4 0 1 1 8 0v3 M12 14v3",
    "star": "M10 3q0 9 9 9-9 0-9 9 0-9-9-9 9 0 9-9z M19 2v6M16 5h6",
    "monitor": "M2 4h20v13H2z M12 17v4M7 21h10",
    "eye": "M2 12Q12-3 22 12 12 27 2 12z M15 12a3 3 0 1 1-6 0 3 3 0 1 1 6 0",
    "refresh": "M21 5v6h-6M3 19v-6h6 M21 11A9 9 0 0 0 4 8 M3 13a9 9 0 0 0 17 3",
    "code": "M7 7l-5 5 5 5 M17 7l5 5-5 5 M14 3l-4 18",
    "back": "M21 12H4M10 6l-6 6 6 6",
}


def icon(name):
    return f'<svg class="icon i-{name}" viewBox="0 0 24 24" aria-hidden="true"><path d="{ICONS[name]}"/></svg>'


def source(key):
    kind, sep, part = key.partition(":")
    filename = {
        "A": f"src/Dse.Api/{part}.cs", "D": f"src/Dse.Domain/{part}.cs",
        "W": f"web/src/{part}", "F": part
    }.get(kind if sep else "", f"src/Dse.Infrastructure/{key}.cs")
    if not (ROOT / filename).is_file():
        raise ValueError("Missing source " + filename)
    return f'<a href="../../{filename}" title="{filename}">{Path(filename).name}</a>'


def check():
    if len(ROUTES) != len(DATA["routes"]):
        raise ValueError("Duplicate step ID")
    coverage = {key for row in DATA["overview"] for key in row["flow"]}
    if coverage != set(ROUTES):
        raise ValueError("Overview coverage " + str(coverage ^ set(ROUTES)))
    for row in DATA["roles"] + DATA["overview"]:
        if not set(row["flow"]) <= set(ROUTES):
            raise ValueError("Unknown link " + row["name"])
    for stage in SAMPLE["phases"]:
        if sum(stage["counts"]) != SAMPLE["evidence"] or stage["prompt"] not in ROUTES[stage["id"]]["prompts"]:
            raise ValueError("Check captured stage " + stage["id"])
    if len(SAMPLE["sections"]) != len(SAMPLE["phases"][1]["counts"]):
        raise ValueError("Check workbook section count")
    if SAMPLE["phases"][1]["counts"] != SAMPLE["phases"][2]["counts"]:
        raise ValueError("Check workbook coverage")


def heading(key, title, desc):
    return f'<header class="heading"><div><p class="kicker">{key}</p><h1>{title}</h1><p>{desc}</p></div></header>'


def pill(ai, label=None):
    return '<span class="pill {}">{}{}</span>'.format("ai" if ai else "local", icon("star" if ai else "monitor"),
                                                       label or (MODEL if ai else "アプリ内"))


def chips(items):
    return "".join(f'<a class="chip" href="#step-{k}">{NUMBERS[k]} {ROUTES[k]["title"]}{icon("go")}</a>' for k in items)


def overview():
    heads = ["誰が、いつ", "何をどう変換", "どこに保存", "誰にどう見える"]
    cols = "".join(f'<span><i>0{i}</i>{h}</span>' for i, h in enumerate(heads, 1))
    rows = []
    for idx, row in enumerate(DATA["overview"]):
        cells = ""
        for n, (main, desc, *flag) in enumerate(row["cells"]):
            key = flag[0] if flag else ""
            text = {"local": "送信なし", "ai": "OpenAI", "conditional": "条件付き"}[key] if key else ""
            badge = f'<em class="{key}">{text}</em>' if key else ""
            arrow = icon("right") if n < 3 else icon("go")
            cells += f'<span class="cell col-{n}"><small>{heads[n]}</small><b>{main}{badge}</b><span>{desc}</span>{arrow}</span>'
        flow = ",".join(row["flow"])
        rows.append(f'''<a class="route row-{idx}" href="#step-{row['flow'][0]}" data-path="path-{row['key']}" data-flow="{flow}" data-name="{row['label']}">
          <span class="rname">{icon(row["icon"])}<b>{row["label"]}</b></span>{cells}</a>''')
    return f'''<section id="map" class="page" aria-label="全体図">
      <div class="intro">
        <div><p class="kicker">DSE Growth Loop　/　ローカル版の実装</p>
          <h1>AIとデータの流れ</h1>
          <p class="intro-desc">ローカル版の AI 処理には <strong>{MODEL}</strong> を使用。匿名の協力者は、AI で意味を照合する方法と、登録語で探す方法を選べます。</p>
        </div>
        <a class="callout" href="#example"><span>登録済み Excel の実測を見る {icon("right")}</span>
          <strong>353<small>件の根拠</small> {icon("right")} 35<small>回の推論</small></strong></a>
      </div>
      <div class="legend"><span class="action">各行を選ぶと、入力から閲覧までを順に追えます。</span>
        <span class="key ai">OpenAI に送信</span><span class="key conditional">条件を満たすと送信</span><span class="key local">アプリ内で完結</span></div>
      <div class="routes">
        <div class="columns"><span>処理の入口</span>{cols}</div>
        {''.join(rows)}
      </div>
      <div class="map-foot"><span>{icon("lock")} 送信の区分は Live での推論時。Mock はすべて外部送信なし。</span>
      <a href="#history">過去の実行を確認 {icon("right")}</a><a href="#steps">{len(ROUTES)}工程と実装を調べる {icon("right")}</a></div>
      <div class="print-index" hidden><a href="#example">2　Excel と相談</a><a href="#roles">3　閲覧権限</a><a href="#storage">4　保存先</a><a href="#history">5　実行履歴</a><a href="#steps">6〜　工程別の詳細</a></div>
    </section>'''


def example():
    s = SAMPLE
    phases, types = s["phases"], s["sections"]
    total = s["evidence"]
    projects = sum(n for n, k in zip(phases[1]["counts"], types) if k == "project")
    calls = sum(len(p["counts"]) for p in phases)
    adopted, names = [sum(k[i] for k in s["skills"]) for i in (1, 2)]
    stages = []
    for p in phases:
        bars = "".join(f'<span style="--n:{n}" title="{i}回目 · 根拠{n}件">{n}</span>' for i, n in enumerate(p["counts"], 1))
        stages.append(f'''<a class="stage" href="#step-{p['id']}">
          <span class="slabel">{p['label']} <strong>{len(p['counts'])}回</strong></span>
          <span class="bars">{bars}</span><b class="total">{total}件 {icon("check")}</b>
          <span class="tokens">入力 {p["input"]:,}　出力 {p["output"]:,}</span></a>''')
    skills = "".join(f'''<div class="skill"><span>{label}</span><span class="measure">
        <i style="width:{raw / s['skills'][0][1] * 100:.2f}%"></i><i style="width:{count / s['skills'][0][1] * 100:.2f}%"></i></span>
        <span>{raw}件</span>{icon("right")}<b>{count}件</b></div>''' for label, raw, count in s["skills"])
    mix = "".join(f'<span class="{kind}">{n}</span>' for kind, n in zip(types, phases[1]["counts"]))
    queries = "".join(f'''<article class="query"><h3>「{label}」</h3>
        <div class="term"><code>{word}</code>{icon('right')}<b>{reason}</b></div><p>{note}</p>
        <div class="result"><b>{count}</b><span>{match}</span></div></article>''' for label, word, reason, match, count, note in s["queries"])
    metrics = [(f"{total}件", "3シートの根拠"), (f"{calls}回", "成功した API 呼び出し"),
               (f"{len(types)}区分", "案件と案件外の文脈"), (f"{adopted}件", "採用した延べ記載"), (f"{names}件", "分類別の表示名")]
    values = "".join(f'<div><strong>{value}</strong><span>{text}</span>{icon("right")}</div>' for value, text in metrics)
    return f'''<section id="example" class="page" aria-label="Excel と相談の実例">
      {heading("登録済みダミーデータ　/　" + s['sourceDate'] + " の保存記録", "Excel から協力候補になるまで",
      f"第{s['version']}版を {MODEL} で処理した実績と、2件の相談での照合例。原本・個人名・内部 ID は表示していません。")}
      <div class="metrics">{values}</div>
      <div class="box batch"><div class="box-head"><h2>同じ353件を、3工程で確認</h2>{pill(True)}</div>
        <p>帯の数字は各回の根拠数、入力と出力はトークン数。各工程で353件を照合し、欠落・重複は0件でした。</p>
        {''.join(stages)}
        <p class="sum">合計　入力 {sum(p['input'] for p in phases):,}　出力 {sum(p['output'] for p in phases):,} トークン　·　約{s['seconds']}秒　·　再試行0回</p>
      </div>
      <div class="twocol">
        <div class="box"><h2>検索対象は7案件</h2>
          <p>14区分を原本順に表示。数字は区分ごとの根拠数です。</p>
          <div class="mix">{mix}</div>
          <div class="mix-keys"><span class="key local">案件7区分 · {projects}件</span><span class="key soft">案件外7区分 · {total-projects}件</span></div>
          <p>案件の期間は重複を除いて{s["months"]}か月。案件外の説明も原文として保持し、記入例・操作説明・自己PRからのスキル採用は0件でした。</p>
        </div>
        <div class="box"><h2>同じ分類・表示名で集約</h2>
          <div class="skill-legend"><span>延べ記載</span><span>表示名</span></div>{skills}
          <p>別名の重複3件と引用にない表現1件は保留。表示件数は熟練度や経験人数を示しません。</p>
        </div>
      </div>
      <div class="box queries"><div class="box-head"><h2>登録語で検索した場合</h2>{pill(False, "追加の推論 0回")}</div>
        <p>タイトルと本文から語を取り出した例です。<a href="anonymous-matching.html#checks">AI 検索での一致理由・順位の実測を見る</a></p>
        <div class="twocol">{queries}</div>
        <div class="status">{icon("people")}<div><b>保存時点では両ルームに2人が参加</b><p>各ルームで協力者1人が承諾済みです。すでに参加している人は、新しい候補には表示されません。両ルームとも自動の AI 支援は停止中です。</p></div></div>
      </div>
      <p class="footnote">保存済みの処理結果を集計しました。秒数は最初の推論記録から最後の応答までです。各候補の意味や検索精度を評価した数値ではありません。 <a href="{PROOF}">取込の検証記録</a></p>
      <div class="links">{chips(["mine", "invite", "participate"])}</div>
    </section>'''


def roles():
    members = "".join(f'''<article class="person">
      <div><h2>{r['name']}</h2><span class="role">{r['role']}</span></div>
      <div><b>{r['screen']}</b><p>{r['can']}</p></div><p>{r['limit']}</p>
      <a href="#step-{r['flow'][0]}" data-path="who-{r['id']}" data-flow="{','.join(r['flow'])}" data-name="{r['name']}の関連工程">{len(r['flow'])}工程{icon("go")}</a></article>''' for r in DATA["roles"])
    search = [
        ("登録されたスキル", "マイページ", "本人の技能名と出典", "選んだ分類と名前で画面内を絞り込む", "mine"),
        ("匿名の候補を確認", "活動ルーム", "協力できる人", "AI で実務・技術を照合して順位付け。登録語検索は送信なし", "invite"),
        ("事例を探す", "事例・ナレッジ", "承認済みの要約", "正規化後の語のいずれかに一致。空欄では一覧", "browse"),
        ("自然文で検索", "validation.html", "人・部署活動・事例", "質問を条件に変換し、候補があれば AI で再順位付け", "conditions"),
        ("参考事例を紹介", "支援が有効な会話", "全参加者が読める事例", "有用性を判定後、検索と順位付けを実施", "assist")
    ]
    conditional = {'invite', 'conditions', 'assist'}
    rows = "".join(f'''<a class="entry" href="#step-{key}"><div><b>{op}</b><small>{screen}</small></div>
        <span>{target}</span><span>{how}</span>{pill(key in conditional, "条件付きで送信" if key in conditional else "送信なし")}{icon('go')}</a>'''
        for op, screen, target, how, key in search)
    return f'''<section id="roles" class="page" aria-label="閲覧権限">
      {heading("画面と権限", "どの画面から、誰が探せるか", "同じ「検索」でも、開く画面によって対象と OpenAI への送信内容が変わります。")}
      <div class="box entries"><h2>よく使う検索の違い</h2>{rows}</div>
      <div class="box persons"><h2>役割ごとに見える情報</h2>
        <div class="person labels"><b>利用者と必要な権限</b><b>できること</b><b>見えないもの・利用条件</b><span></span></div>{members}
      </div>
      <p class="footnote">{icon("lock")} 実名開示、事例公開、分析利用はそれぞれ独立した同意です。Demo の役割切替はダミーデータの確認用です。</p>
    </section>'''


def storage():
    stores = "".join(f'''<article id="store-{key}" class="store"><div><h3>{title}</h3><code>{file}</code></div>
        <div><b>{entities}</b><p>{text}</p></div>
        <div>{source(src)}<a href="#step-{route}">工程 {NUMBERS[route]} {icon('go')}</a></div></article>'''
        for key, title, file, entities, text, src, route in DATA["stores"])
    return f'''<section id="storage" class="page" aria-label="保存先">
      {heading("サーバーとファイル", "外部へ送るもの、Mac に残すもの", "現在のローカル起動では、推論が必要なときだけ .NET サーバーが OpenAI API を呼び出します。")}
      <div class="boundary">
        <article>{icon("monitor")}<h2>ブラウザー</h2><p>社員画面・検証画面</p><small>表示と操作。API キーは受け取らない。</small></article>{icon("right")}
        <article>{icon("layers")}<h2>.NET API と Worker</h2><p>権限・版・引用を確認</p><small>ローカルでは API と同じプロセスでバックグラウンド処理も実行。</small></article>{icon("right")}
        <article class="openai">{icon("star")}<h2>OpenAI · {MODEL}</h2><p>本文・根拠など → 構造化 JSON</p><small>Chat Completions · strict=true · store=false</small></article>
      </div>
      <div class="connection">
        <p><b>送信先</b>　<code>{DATA["endpoint"]}</code></p>
        <p>処理ごとに必要な本文を送ります。短い参照 ID への置換は本文中の個人情報を取り除くものではありません。store=false はリクエストの設定で、提供元の全保管期間を示すものではありません。</p>
        <p>返却モデル・JSON の形式・ID・引用や確率を検査し、条件を満たす結果だけを採用します。異常時は保留や失敗として記録します。</p>
      </div>
      <div class="box stores"><div class="box-head"><h2>ローカルの保管場所</h2><code>.artifacts/local-openai/</code></div>
        <p>パスはリポジトリ直下からの相対位置です。catalog と conversations は records.json 内の論理的な区分です。</p>
        {stores}
      </div>
      <div class="notes">
        <p><b>管理上の注意</b>　これらのファイルに原文や発言が残ります。画面の匿名化や公開撤回は、Mac 上のファイル自体を削除する機能ではありません。Azure 配置の設計は <a href="architecture.html">別図</a>です。</p>
      </div>
      <div class="sources">{icon('code')} {source('F:scripts/run-local.py')}{source('AiOptions')}{source('AiRegistration')}{source('AiTransport')}{source('AiCodecs')}{source('LocalRecordStore')}</div>
    </section>'''


def history():
    data = DATA["history"]
    actual = sum(sum(m["counts"]) for m in data["models"])
    saved = sum(data["replay"])
    total = saved + actual
    def count_row(label, counts, failed, badge):
        return f'''<tr><th scope="row"><span>{badge}</span><code>{label}</code></th>
          {''.join(f'<td>{n}</td>' for n in counts)}<td><b>{sum(counts)}</b></td><td>{failed}</td></tr>'''

    rows = "".join(count_row(m["id"], m["counts"], m["failed"], m["label"]) for m in data["models"])
    rows += count_row("保存済みの応答", data["replay"], 0, "再利用")
    segments = [(m["label"], sum(m["counts"])) for m in data["models"]] + [("再利用", saved)]
    band = "".join(f'<span style="flex:{n}" title="{label} {n}件">{n}</span>' for label, n in segments)
    facts = "".join(f'''<a class="fact" href="#step-{key}"><h3>{title}{icon("go")}</h3><p>{detail}</p></a>'''
                    for title, detail, key in data["facts"])
    return f'''<section id="history" class="page" aria-label="実行履歴">
      {heading("保存記録の集計　/　最終更新 " + data["updated"], "モデル別の実行履歴",
       "ここでは元の Live 保存先だけを集計しています。別の保存先で行った匿名候補検索の実送信は含みません。")}
      <div class="box ledger">
        <div class="box-head"><h2>AI 実行記録 {total}件</h2><code>records.json · aiRun</code></div>
        <p>モデルを切り替える前の履歴も残っています。実送信{actual}件と、送信を伴わない再利用{saved}件を分けて集計しています。</p>
        <div class="band">{band}</div>
        <table><caption>件数は1回の処理を1件と数え、失敗も合計に含めています。</caption>
        <thead><tr><th scope="col">モデル・処理</th><th scope="col">Excel<br>構造化</th><th scope="col">分類<br>判定</th><th scope="col">技能<br>抽出</th><th scope="col">再順位<br>付け</th><th scope="col">合計</th><th scope="col">うち<br>失敗</th></tr></thead>
        <tbody>{rows}</tbody></table>
        <p>提供元の要求 ID は{actual}件すべて別です。再利用{saved}件はすべて旧設定で得た応答が元で、追加の送信は0回でした。金額や請求回数を示す数字ではありません。</p>
        <div class="status">{icon("check")}<div><b>第12版の35回は現設定での56回に含まれます。</b>
        <p>第11版で1回、出力上限によって停止しました。第12版は出力枠を拡大して全35回に成功。旧設定の失敗7件は応答の形式検査で検出しました。</p></div></div>
      </div>
      <div class="box"><h2>この保存先で確認できた状態</h2>
        <div class="facts">{facts}</div>
        <p>検証用の自然文検索の履歴は2件。いずれも旧設定の実行です。現在の起動設定で新たに送るときは {MODEL} を使います。</p>
      </div>
      <div class="notes">
        <p><b>Live の起動</b>　<code>python3 scripts/run-local.py --openai</code> で有料の実 API を使用。アプリの費用管理は無効で、同時1件・試行1回、入力16,000・出力8,000トークンです。</p>
        <p><b>Mock の起動</b>　<code>python3 scripts/run-local.py</code> は模擬応答で、保存先は <code>.artifacts/local-mock/</code>。この資料は起動不要で、開いても送信しません。</p>
        <p><b>記録の範囲</b>　この集計は固定です。運用中のジョブや他の検証結果を自動追跡しません。Codex で選択するモデルはこのアプリの設定に影響しません。</p>
      </div>
      <div class="links">{chips(["structure","conditions","assist"])}</div>
    </section>'''


def step(r):
    ai = bool(r['prompts'])
    labels = ["入力", "変換", "保存先", "見える人と画面"]
    tags = ["input", "transform", "save", "view"]
    info = "".join(f'<div><dt>{icon(sym)}{title}</dt><dd>{escape(r[t])}</dd></div>'
                   for title, t, sym in zip(labels, tags, ("file", "refresh", "db", "eye")))
    versions = "".join(f'<code>{key}</code>' for key in r["prompts"])
    versions = f'<div class="versions">指示・仕様の版 {versions}</div>' if ai else ""
    return f'''<article class="step" id="step-{r["id"]}" data-group="{r["group"]}" data-mode="{'ai' if ai else 'local'}">
        <header><span class="number">{NUMBERS[r['id']]}</span><div><h2>{escape(r["title"])}</h2>
            <p>{escape(r["action"])}</p></div>{pill(ai, r.get('override'))}</header>
        <dl>{info}</dl><p class="guard">{icon("lock")}{escape(r["guard"])}</p>
        <div class="tech"><code>{escape(r["api"])}</code>{versions}</div>
        <div class="sources">{icon('code')} {''.join(source(k) for k in r["sources"])}</div>
    </article>'''


def steps():
    groups = "".join(f'<option value="{g["id"]}">{g["name"]}</option>' for g in DATA["groups"])
    items = list(ROUTES.values())
    pages = []
    for start in range(0, len(items), 3):
        cards = "".join(step(r) for r in items[start:start+3])
        pages.append(f'''<div class="sheet"><h2 class="print-title">工程 {start+1:02} — {min(start+3,len(items)):02}　/　DSE Growth Loop</h2>{cards}</div>''')
    return f'''<section id="steps" class="page" aria-label="全工程">
      <div class="catalog-head">
        {heading("工程別の詳細", "入力から閲覧までを調べる", "モデル名は Live で推論する場合の設定。条件やキャッシュによって実際の送信回数は変わります。")}
        <div class="filters">
          <label>{icon('search')}<input id="filter" type="search" aria-label="工程を検索" placeholder="画面名・モデル・保存先など"></label>
          <select id="group" aria-label="処理の種類"><option value="">すべての処理</option>{groups}</select>
          <select id="mode" aria-label="送信先"><option value="">すべての送信先</option>
            <option value="ai">OpenAI を利用</option><option value="local">アプリ内で完結</option></select>
          <button id="clear">絞り込み解除</button>
        </div>
        <div class="selection"><strong id="count" role="status" aria-live="polite"></strong><a href="#map">{icon('back')}全体図</a></div>
        <div id="chain" class="links"></div><div id="empty" hidden>該当する工程はありません。検索語か絞り込み条件を変更してください。</div>
      </div>
      <div class="list">{''.join(pages)}</div>
      <p class="footnote">汎用の要約処理 SummarizeAsync も定義されていますが、通常画面からの呼び出しはありません。事例化には専用の knowledge-draft-v2 を使います。実装ファイルへのリンクは、このリポジトリ内で利用できます。{source("AiService")}</p>
      <a href="#map" class="return">{icon('back')} 全体図に戻る</a>
    </section>'''


def render():
    check()
    short = ["全体図", "実例", "権限", "保存先", "履歴", "全工程"]
    nav = ''.join(f'<a href="#{page}" aria-label="{name}">{icon(sym)}<span>{name}</span><small>{short[i]}</small></a>'
                  for i, (page, sym, name) in enumerate(NAV))
    style = (ASSETS / "guide.css").read_text(encoding="utf-8")
    script = (ASSETS / "guide.js").read_text(encoding="utf-8")
    return f'''<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="color-scheme" content="light dark">
<meta name="description" content="DSE Growth Loop の AI 処理、登録済み Excel と相談の実例、閲覧権限、検索と保存のしくみ">
<title>AIとデータの流れ | DSE Growth Loop</title>
<style>{style}</style>
</head>
<body>
<a href="#main" class="skip">本文へ移動</a>
<header class="top">
  <div class="wrap brand">
    <a href="#map" class="word"><svg viewBox="0 0 36 36" aria-hidden="true"><rect x="0" y="0" width="36" height="36" rx="10" fill="currentColor"/>
      <path d="M18 9a9 9 0 1 0 9 9h-9v9" stroke="#fff" fill="none" stroke-width="3"/><circle cx="26" cy="10" r="3" fill="#9de6cc"/></svg>
      DSE <span>Growth Loop</span></a>
    <div class="tools"><span>{DATA["asOf"].replace('-', '.')} 時点</span>
      <button id="theme" aria-label="ダーク表示を切り替える" aria-pressed="false">{icon('moon')}{icon('sun')}</button>
      <button id="print" aria-label="全ページを印刷">{icon('print')}<span>印刷</span></button></div>
  </div>
  <nav class="wrap" aria-label="表示を切り替える">{nav}</nav>
</header>
<main id="main" class="wrap" tabindex="-1">{overview()}{example()}{roles()}{storage()}{history()}{steps()}</main>
<footer class="wrap"><span>DSE Growth Loop　·　{DATA['asOf']} 時点の実装と保存記録</span>
    <span>この資料を開いても AI は実行されません。</span></footer>
<script>{script}</script>
</body>
</html>
'''


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Check that the rendered file is up to date")
    args = parser.parse_args()
    result = render()
    output = DOC / "ai-guide.html"
    if args.check:
        if not output.exists() or result != output.read_text(encoding="utf-8"):
            raise SystemExit("Regenerate ai-guide.html with python3 scripts/render_ai_guide.py")
    else:
        output.write_text(result, encoding="utf-8")
    print(f"{len(ROUTES)} steps, {len(DATA['overview'])} paths, {len(result.encode())} bytes")
