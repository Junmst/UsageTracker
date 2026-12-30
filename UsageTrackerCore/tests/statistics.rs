use rusqlite::{Connection, params};
use serde_json::{Value, json};
use shiji_core::stats::Engine;
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::atomic::{AtomicU64, Ordering};

static NEXT: AtomicU64 = AtomicU64::new(0);
struct Fixture {
    directory: PathBuf,
    connection: Connection,
}
impl Fixture {
    fn new() -> Self {
        let directory = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("target")
            .join(format!(
                "stats-test-{}-{}",
                std::process::id(),
                NEXT.fetch_add(1, Ordering::Relaxed)
            ));
        std::fs::create_dir_all(&directory).unwrap();
        let connection = Connection::open(directory.join("usage-tracker.db")).unwrap();
        connection.execute_batch("PRAGMA journal_mode=WAL;
            CREATE TABLE UsageSessions(Id TEXT PRIMARY KEY,ProcessName TEXT,WindowTitle TEXT,StartTime TEXT,EndTime TEXT,ManualSubject TEXT,ParallelActivitiesJson TEXT,IsDeleted INTEGER DEFAULT 0);
            CREATE TABLE UsageDataVersion(Id INTEGER PRIMARY KEY,Version INTEGER); INSERT INTO UsageDataVersion VALUES(1,1);
            CREATE TABLE UsageChangeLog(Version INTEGER PRIMARY KEY,SessionId TEXT);
            CREATE TRIGGER ti AFTER INSERT ON UsageSessions BEGIN UPDATE UsageDataVersion SET Version=Version+1; INSERT INTO UsageChangeLog SELECT Version,NEW.Id FROM UsageDataVersion; END;
            CREATE TRIGGER tu AFTER UPDATE ON UsageSessions BEGIN UPDATE UsageDataVersion SET Version=Version+1; INSERT INTO UsageChangeLog SELECT Version,NEW.Id FROM UsageDataVersion; END;
            CREATE TRIGGER td AFTER DELETE ON UsageSessions BEGIN UPDATE UsageDataVersion SET Version=Version+1; INSERT INTO UsageChangeLog SELECT Version,OLD.Id FROM UsageDataVersion; END;
            CREATE TABLE ActiveSession(SingletonId INTEGER PRIMARY KEY,Id TEXT,ProcessName TEXT,WindowTitle TEXT,StartTime TEXT,EndTime TEXT,ManualSubject TEXT,ParallelActivitiesJson TEXT,LastCapturedAt TEXT);").unwrap();
        let fixture = Self {
            directory,
            connection,
        };
        fixture.settings(json!({"SubjectDefinitions":[{"Name":"学习","Parents":[{"Name":"编程","Children":["Rust"]}],"Children":[]}],"SubjectKeywordRules":{"学习":["学习"],"Rust":["Rust*学习"]}}));
        fixture
    }
    fn settings(&self, value: Value) {
        std::fs::write(
            self.directory.join("settings.json"),
            serde_json::to_vec(&value).unwrap(),
        )
        .unwrap();
    }
    fn engine(&self) -> Engine {
        Engine::open(
            self.directory.join("usage-tracker.db"),
            self.directory.join("settings.json"),
        )
        .unwrap()
    }
    fn add(&self, id: &str, start: &str, end: &str, title: &str, subject: Option<&str>) {
        self.connection.execute("INSERT INTO UsageSessions(Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject) VALUES(?1,'app',?2,?3,?4,?5)",params![id,title,start,end,subject]).unwrap();
    }
    fn query(&self, engine: &mut Engine, path: &str, args: &[(&str, &str)]) -> Value {
        engine
            .handle(
                path,
                &args
                    .iter()
                    .map(|(k, v)| (k.to_string(), v.to_string()))
                    .collect::<HashMap<_, _>>(),
            )
            .unwrap()
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.directory);
    }
}

#[test]
fn history_total_does_not_depend_on_page_size_or_offset() {
    let f = Fixture::new();
    f.add(
        "a",
        "2026-12-28T05:00:00+08:00",
        "2026-12-28T06:00:00+08:00",
        "学习",
        None,
    );
    f.add(
        "b",
        "2026-12-29T05:00:00+08:00",
        "2026-12-29T07:00:00+08:00",
        "Rust 学习",
        None,
    );
    let mut e = f.engine();
    let page = f.query(&mut e, "/search", &[("allHistory", "true"), ("take", "1")]);
    assert_eq!(page["totalCount"], 2);
    assert_eq!(page["items"].as_array().unwrap().len(), 1);
    assert_eq!(page["totalDurationSeconds"], 10800.0);
    assert_eq!(page["pageDurationSeconds"], 7200.0);
    let next = f.query(
        &mut e,
        "/search",
        &[("allHistory", "true"), ("skip", "1"), ("take", "1")],
    );
    assert_eq!(next["totalDurationSeconds"], 10800.0);
    assert_eq!(next["pageDurationSeconds"], 3600.0);
}
#[test]
fn four_am_clipping_is_shared_by_search_overview_and_distribution() {
    let f = Fixture::new();
    f.add(
        "cross",
        "2026-12-29T03:00:00.1234567+08:00",
        "2026-12-29T05:00:00.1234567+08:00",
        "学习",
        None,
    );
    let mut e = f.engine();
    let search = f.query(&mut e, "/search", &[("date", "2026-12-29")]);
    assert!((search["totalDurationSeconds"].as_f64().unwrap() - 3600.1234567).abs() < 0.00001);
    let overview = f.query(&mut e, "/overview", &[("date", "2026-12-29")]);
    assert_eq!(overview["totalSeconds"], 7200.0);
    assert_eq!(overview["trackedDays"], 2);
    assert_eq!(overview["todaySeconds"], search["totalDurationSeconds"]);
    let distribution = f.query(
        &mut e,
        "/distribution",
        &[
            ("from", "2026-12-29"),
            ("to", "2026-12-29"),
            ("mergeMode", "exact"),
        ],
    );
    assert_eq!(
        distribution["summary"]["totalSeconds"],
        search["totalDurationSeconds"]
    );
}
#[test]
fn expressions_manual_scopes_and_deleted_snapshots_are_preserved() {
    let f = Fixture::new();
    f.settings(json!({"SubjectDefinitions":[{"Name":"学习","Parents":[{"Name":"编程","Children":["Rust"]}]}],"SubjectKeywordRules":{"学习":["学习"],"Rust":["Rust*学习"]},"ManualSubjectScopes":{"app|学习":[{"EffectiveFrom":"2026-12-29T04:00:00+08:00","Subject":"手动"}]}}));
    f.add(
        "old",
        "2026-12-28T05:00:00+08:00",
        "2026-12-28T06:00:00+08:00",
        "学习",
        None,
    );
    f.add(
        "manual",
        "2026-12-29T05:00:00+08:00",
        "2026-12-29T06:00:00+08:00",
        "学习",
        None,
    );
    f.add(
        "keyword",
        "2026-12-29T06:00:00+08:00",
        "2026-12-29T07:00:00+08:00",
        "Rust 学习",
        None,
    );
    f.add(
        "snapshot",
        "2026-12-29T07:00:00+08:00",
        "2026-12-29T08:00:00+08:00",
        "游戏",
        Some("__SHIJI_SUBJECT_SNAPSHOT__:旧分类"),
    );
    let mut e = f.engine();
    let data = f.query(
        &mut e,
        "/search",
        &[("allHistory", "true"), ("q", "学习-游戏")],
    );
    assert_eq!(data["totalCount"], 3);
    assert_eq!(data["totalDurationSeconds"], 10800.0);
    let grouped = f.query(
        &mut e,
        "/search",
        &[("allHistory", "true"), ("subjectQuery", "编程")],
    );
    assert_eq!(grouped["totalCount"], 1);
    assert_eq!(grouped["items"][0]["manualSubject"], "Rust");
    let history = f.query(
        &mut e,
        "/search",
        &[("allHistory", "true"), ("subjectQuery", "旧分类")],
    );
    assert_eq!(history["items"][0]["subjectSource"], "stored");
    let tree = f.query(&mut e, "/subject-tree", &[("date", "2026-12-29")]);
    assert!(
        tree.as_array()
            .unwrap()
            .iter()
            .any(|v| v["name"] == "已删除分类")
    );
}
#[test]
fn changes_update_totals_and_journal_gaps_force_a_correct_reload() {
    let f = Fixture::new();
    f.add(
        "a",
        "2026-12-29T05:00:00+08:00",
        "2026-12-29T06:00:00+08:00",
        "学习",
        None,
    );
    let mut e = f.engine();
    assert_eq!(
        f.query(&mut e, "/search", &[("allHistory", "true")])["totalDurationSeconds"],
        3600.0
    );
    f.connection
        .execute(
            "UPDATE UsageSessions SET EndTime='2026-12-29T07:00:00+08:00' WHERE Id='a'",
            [],
        )
        .unwrap();
    assert_eq!(
        f.query(&mut e, "/search", &[("allHistory", "true")])["totalDurationSeconds"],
        7200.0
    );
    f.connection
        .execute("UPDATE UsageSessions SET IsDeleted=1 WHERE Id='a'", [])
        .unwrap();
    assert_eq!(
        f.query(&mut e, "/search", &[("allHistory", "true")])["totalDurationSeconds"],
        0.0
    );
    f.add(
        "b",
        "2026-12-29T05:00:00+08:00",
        "2026-12-29T08:00:00+08:00",
        "学习",
        None,
    );
    f.connection
        .execute("DELETE FROM UsageChangeLog", [])
        .unwrap();
    assert_eq!(
        f.query(&mut e, "/search", &[("allHistory", "true")])["totalDurationSeconds"],
        10800.0
    );
}
#[test]
fn ranking_summary_covers_more_than_eighty_processes_and_parallel_time_is_separate() {
    let f = Fixture::new();
    for i in 0..101 {
        f.add(
            &format!("a{i}"),
            "2026-12-29T05:00:00+08:00",
            "2026-12-29T06:00:00+08:00",
            "学习",
            None,
        );
        f.connection
            .execute(
                "UPDATE UsageSessions SET ProcessName=?1 WHERE Id=?2",
                params![format!("app{i}"), format!("a{i}")],
            )
            .unwrap();
    }
    f.connection
        .execute(
            "UPDATE UsageSessions SET ParallelActivitiesJson=?1 WHERE Id='a0'",
            params![
                json!([{"ProcessName":"music","ObservedDuration":"00:30:00","CountInTotal":false}])
                    .to_string()
            ],
        )
        .unwrap();
    let mut e = f.engine();
    let data = f.query(
        &mut e,
        "/stats-summary",
        &[("date", "2026-12-29"), ("kind", "process")],
    );
    assert_eq!(data["totalSeconds"], 363600.0);
    assert_eq!(data["sessionCount"], 101);
    assert_eq!(data["totalParallelSeconds"], 1800.0);
    assert_eq!(data["groupCount"], 102);
}
#[test]
fn chart_merging_is_backend_owned_and_retains_all_three_modes() {
    let f = Fixture::new();
    f.add(
        "a",
        "2026-12-29T05:00:00+08:00",
        "2026-12-29T06:00:00+08:00",
        "学习",
        None,
    );
    f.add(
        "b",
        "2026-12-29T06:00:10+08:00",
        "2026-12-29T07:00:00+08:00",
        "学习",
        None,
    );
    let mut e = f.engine();
    for (mode, count) in [("exact", 2), ("process", 1), ("continuous", 1)] {
        let data = f.query(
            &mut e,
            "/distribution",
            &[
                ("from", "2026-12-29"),
                ("to", "2026-12-29"),
                ("mergeMode", mode),
            ],
        );
        assert_eq!(
            data["chartRows"][0]["segments"].as_array().unwrap().len(),
            count
        );
        assert_eq!(data["formatVersion"], 2);
        assert_eq!(data["summary"]["sessionCount"], 2);
        assert_eq!(data["chartRows"][0]["segments"][0]["sessionId"], "a");
        assert!(data["chartRows"][0]["segments"][0]["session"].is_null());
        let referenced = data["chartRows"][0]["segments"]
            .as_array()
            .unwrap()
            .iter()
            .map(|segment| segment["sessionId"].as_str().unwrap())
            .collect::<std::collections::HashSet<_>>();
        assert_eq!(data["sessions"].as_array().unwrap().len(), referenced.len());
        assert!(
            data["sessions"]
                .as_array()
                .unwrap()
                .iter()
                .any(|session| session["id"] == "a"
                    && session["windowTitle"] == "学习"
                    && session["manualSubject"] == "学习")
        );
        assert!(data["sessions"][0]["startTime"].is_null());
        assert!(data["sessions"][0]["parallelActivities"].is_null());
    }
}
#[test]
fn errors_are_not_replaced_by_successful_zero_statistics() {
    let f = Fixture::new();
    let mut e = f.engine();
    assert!(
        e.handle(
            "/search",
            &HashMap::from([("date".to_owned(), "bad".to_owned())])
        )
        .is_err()
    );
    f.connection.execute("INSERT INTO UsageSessions(Id,ProcessName,WindowTitle,StartTime) VALUES('bad','a','a','invalid')",[]).unwrap();
    assert!(e.handle("/search", &HashMap::new()).is_err());
}
