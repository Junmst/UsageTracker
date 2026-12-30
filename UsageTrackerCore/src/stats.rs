use chrono::{Datelike, Duration, Local, NaiveDate, NaiveDateTime, Timelike};
use rusqlite::{Connection, OpenFlags, OptionalExtension, params, params_from_iter};
use serde::Serialize;
use serde_json::{Value, json};
use std::collections::{BTreeMap, HashMap, HashSet};
use std::path::PathBuf;
use std::sync::Arc;
use std::time::Duration as StdDuration;

const TICKS_SECOND: i64 = 10_000_000;
const TICKS_DAY: i64 = 86400 * TICKS_SECOND;
const SNAPSHOT: &str = "__SHIJI_SUBJECT_SNAPSHOT__:";
type RuleScore = (
    usize,
    usize,
    usize,
    usize,
    std::cmp::Reverse<usize>,
    std::cmp::Reverse<usize>,
);

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Row {
    pub id: String,
    pub process_name: String,
    pub window_title: String,
    pub start_time: String,
    pub end_time: Option<String>,
    pub manual_subject: Option<String>,
    #[serde(skip)]
    pub start: i64,
    #[serde(skip)]
    pub end: Option<i64>,
}

#[derive(Clone)]
struct Rule {
    subject: String,
    expression: String,
    terms: Vec<String>,
    code: Vec<super::Op>,
    subject_order: usize,
    rule_order: usize,
}
#[derive(Clone, Default)]
struct Resolution {
    subject: Option<String>,
    source: &'static str,
    rule: Option<String>,
}

pub struct Engine {
    connection: Connection,
    settings_path: PathBuf,
    database_path: PathBuf,
    settings_stamp: Option<(std::time::SystemTime, u64)>,
    settings: Value,
    rules: Vec<Rule>,
    scopes: HashMap<String, Vec<(i64, Option<String>)>>,
    keyword_cache: HashMap<(String, String), Resolution>,
    scope_key_cache: HashMap<(String, String), Option<String>>,
    scope_index: HashMap<String, Vec<String>>,
    scope_cache: HashMap<(String, i64), Option<String>>,
    resolution_cache: HashMap<(String, String, i64), Resolution>,
    rows: HashMap<String, Arc<Row>>,
    version: Option<i64>,
    parallel: HashMap<String, Value>,
    overview_cache: HashMap<String, Value>,
    daily_cache: HashMap<String, Value>,
    ranking_cache: HashMap<String, Vec<Value>>,
}

pub fn parse_time(text: &str) -> Result<i64, String> {
    let naive = if let Ok(time) = chrono::DateTime::parse_from_rfc3339(text) {
        time.naive_local()
    } else {
        NaiveDateTime::parse_from_str(text, "%Y-%m-%dT%H:%M:%S%.f")
            .map_err(|_| "Invalid stored date".to_owned())?
    };
    Ok(naive.and_utc().timestamp() * TICKS_SECOND + naive.nanosecond() as i64 / 100)
}
fn now() -> i64 {
    let n = Local::now().naive_local();
    n.and_utc().timestamp() * TICKS_SECOND + n.nanosecond() as i64 / 100
}
fn business_today() -> NaiveDate {
    (Local::now().naive_local() - Duration::hours(4)).date()
}
fn day_start(date: NaiveDate) -> i64 {
    date.and_hms_opt(4, 0, 0).unwrap().and_utc().timestamp() * TICKS_SECOND
}
fn overlap(row: &Row, start: i64, end: i64, at: i64) -> i64 {
    (row.end.unwrap_or(at).min(end) - row.start.max(start)).max(0)
}
fn normalized(text: Option<&str>) -> Option<String> {
    text.map(str::trim)
        .filter(|s| !s.is_empty() && !matches!(*s, "空分类" | "未分类" | "__SHIJI_EMPTY_SUBJECT__"))
        .map(str::to_owned)
}

#[cfg(windows)]
#[link(name = "kernel32")]
unsafe extern "system" {
    fn CompareStringOrdinal(
        a: *const u16,
        alen: i32,
        b: *const u16,
        blen: i32,
        ignore_case: i32,
    ) -> i32;
}

fn eq_ignore_case(a: &str, b: &str) -> bool {
    if a.is_ascii() && b.is_ascii() {
        return a.eq_ignore_ascii_case(b);
    }
    #[cfg(windows)]
    {
        let a: Vec<u16> = a.encode_utf16().collect();
        let b: Vec<u16> = b.encode_utf16().collect();
        unsafe {
            CompareStringOrdinal(a.as_ptr(), a.len() as i32, b.as_ptr(), b.len() as i32, 1) == 2
        }
    }
    #[cfg(not(windows))]
    {
        a.to_uppercase() == b.to_uppercase()
    }
}
fn contains(text: &str, term: &str) -> bool {
    if term.is_empty() {
        return true;
    }
    if text.contains(term) {
        return true;
    }
    if text.is_ascii() && term.is_ascii() {
        return text
            .as_bytes()
            .windows(term.len())
            .any(|w| w.eq_ignore_ascii_case(term.as_bytes()));
    }
    #[cfg(windows)]
    {
        let a: Vec<u16> = text.encode_utf16().collect();
        let b: Vec<u16> = term.encode_utf16().collect();
        if b.len() > a.len() {
            return false;
        }
        a.windows(b.len()).any(|w| unsafe {
            CompareStringOrdinal(w.as_ptr(), w.len() as i32, b.as_ptr(), b.len() as i32, 1) == 2
        })
    }
    #[cfg(not(windows))]
    {
        text.to_uppercase().contains(&term.to_uppercase())
    }
}
fn ci_get<'a>(object: &'a Value, key: &str) -> Option<&'a Value> {
    object
        .as_object()?
        .iter()
        .find(|(k, _)| k.eq_ignore_ascii_case(key))
        .map(|(_, v)| v)
}
fn field<'a>(object: &'a Value, key: &str) -> &'a str {
    ci_get(object, key).and_then(Value::as_str).unwrap_or("")
}
fn array<'a>(object: &'a Value, key: &str) -> &'a [Value] {
    ci_get(object, key)
        .and_then(Value::as_array)
        .map(Vec::as_slice)
        .unwrap_or(&[])
}
fn decode_row(row: &rusqlite::Row<'_>) -> rusqlite::Result<Row> {
    let start_time: String = row.get(3)?;
    let end_time: Option<String> = row.get(4)?;
    let start = parse_time(&start_time).map_err(|e| {
        rusqlite::Error::FromSqlConversionFailure(3, rusqlite::types::Type::Text, e.into())
    })?;
    let end = end_time
        .as_deref()
        .map(parse_time)
        .transpose()
        .map_err(|e| {
            rusqlite::Error::FromSqlConversionFailure(4, rusqlite::types::Type::Text, e.into())
        })?;
    Ok(Row {
        id: row.get(0)?,
        process_name: row.get(1)?,
        window_title: row.get(2)?,
        start_time,
        end_time,
        manual_subject: row.get(5)?,
        start,
        end,
    })
}

impl Engine {
    pub fn open(database: PathBuf, settings: PathBuf) -> Result<Self, String> {
        let connection = Connection::open_with_flags(
            &database,
            OpenFlags::SQLITE_OPEN_READ_ONLY | OpenFlags::SQLITE_OPEN_NO_MUTEX,
        )
        .map_err(|e| e.to_string())?;
        connection
            .busy_timeout(StdDuration::from_secs(5))
            .map_err(|e| e.to_string())?;
        connection
            .execute_batch("PRAGMA query_only=ON; PRAGMA read_uncommitted=OFF;")
            .map_err(|e| e.to_string())?;
        Ok(Self {
            connection,
            settings_path: settings,
            database_path: database,
            settings_stamp: None,
            settings: json!({}),
            rules: vec![],
            scopes: HashMap::new(),
            keyword_cache: HashMap::new(),
            scope_key_cache: HashMap::new(),
            scope_index: HashMap::new(),
            scope_cache: HashMap::new(),
            resolution_cache: HashMap::new(),
            rows: HashMap::new(),
            version: None,
            parallel: HashMap::new(),
            overview_cache: HashMap::new(),
            daily_cache: HashMap::new(),
            ranking_cache: HashMap::new(),
        })
    }
    fn refresh(&mut self) -> Result<(), String> {
        let stamp = std::fs::metadata(&self.settings_path)
            .ok()
            .and_then(|m| m.modified().ok().map(|t| (t, m.len())));
        if stamp != self.settings_stamp || self.version.is_none() {
            let text = match std::fs::read_to_string(&self.settings_path) {
                Ok(text) => text,
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => "{}".to_owned(),
                Err(e) => return Err(e.to_string()),
            };
            // Do not replace a valid rules snapshot on a partial or invalid settings write.
            let settings: Value = serde_json::from_str(text.trim_start_matches('\u{feff}'))
                .map_err(|e| e.to_string())?;
            self.load_rules(&settings)?;
            self.settings = settings;
            self.settings_stamp = stamp;
            self.keyword_cache.clear();
            self.scope_key_cache.clear();
            self.scope_index.clear();
            self.scope_cache.clear();
            self.resolution_cache.clear();
            self.overview_cache.clear();
            self.daily_cache.clear();
            self.ranking_cache.clear();
        }
        let tx = self.connection.transaction().map_err(|e| e.to_string())?;
        let version: Option<i64> = match tx
            .query_row("SELECT Version FROM UsageDataVersion WHERE Id=1", [], |r| {
                r.get(0)
            })
            .optional()
        {
            Ok(version) => version,
            Err(rusqlite::Error::SqliteFailure(_, Some(message)))
                if message.contains("no such table") =>
            {
                None
            }
            Err(error) => return Err(error.to_string()),
        };
        if version.is_some() && self.version == version {
            return Ok(());
        }
        let mut delta = match (self.version, version) {
            (Some(a), Some(b)) => b > a && b - a <= 10000,
            _ => false,
        };
        if delta {
            let available: i64 = tx
                .query_row(
                    "SELECT COUNT(*) FROM UsageChangeLog WHERE Version>?1 AND Version<=?2",
                    params![self.version, version],
                    |r| r.get(0),
                )
                .unwrap_or(0);
            delta = available == version.unwrap() - self.version.unwrap();
        }
        let mut replacements = Vec::new();
        let mut removed = Vec::new();
        if delta {
            let mut statement=tx.prepare("SELECT u.Id,u.ProcessName,u.WindowTitle,u.StartTime,u.EndTime,u.ManualSubject,c.SessionId FROM (SELECT DISTINCT SessionId FROM UsageChangeLog WHERE Version>?1) c LEFT JOIN UsageSessions u ON u.Id=c.SessionId AND u.IsDeleted=0").map_err(|e|e.to_string())?;
            let mut cursor = statement
                .query(params![self.version])
                .map_err(|e| e.to_string())?;
            while let Some(row) = cursor.next().map_err(|e| e.to_string())? {
                if row
                    .get::<_, Option<String>>(0)
                    .map_err(|e| e.to_string())?
                    .is_none()
                {
                    removed.push(row.get::<_, String>(6).map_err(|e| e.to_string())?);
                } else {
                    replacements.push(decode_row(row).map_err(|e| e.to_string())?);
                }
            }
        } else {
            let mut statement=tx.prepare("SELECT Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject FROM UsageSessions WHERE IsDeleted=0").map_err(|e|e.to_string())?;
            let rows = statement
                .query_map([], decode_row)
                .map_err(|e| e.to_string())?;
            for row in rows {
                replacements.push(row.map_err(|e| e.to_string())?);
            }
        }
        tx.commit().map_err(|e| e.to_string())?;
        let data_changed = !removed.is_empty() || !replacements.is_empty() || !delta;
        if !delta {
            self.rows.clear();
            self.parallel.clear();
        }
        for id in removed {
            self.rows.remove(&id);
            self.parallel.remove(&id);
        }
        if data_changed {
            self.overview_cache.clear();
            self.daily_cache.clear();
            self.ranking_cache.clear();
            self.resolution_cache.clear();
        }
        for row in replacements {
            self.parallel.remove(&row.id);
            self.rows.insert(row.id.clone(), Arc::new(row));
        }
        self.version = version;
        Ok(())
    }
    fn load_rules(&mut self, settings: &Value) -> Result<(), String> {
        let keyword_rules = ci_get(settings, "SubjectKeywordRules")
            .cloned()
            .unwrap_or(json!({}));
        let mut order = Vec::new();
        for major in array(settings, "SubjectDefinitions") {
            for child in array(major, "Children") {
                if let Some(n) = child.as_str() {
                    order.push(n.to_owned());
                }
            }
            for parent in array(major, "Parents") {
                for child in array(parent, "Children") {
                    if let Some(n) = child.as_str() {
                        order.push(n.to_owned());
                    }
                }
                order.push(field(parent, "Name").to_owned());
            }
            order.push(field(major, "Name").to_owned());
        }
        let mut rules = Vec::new();
        for (subject_order, subject) in order.into_iter().enumerate() {
            let configured = keyword_rules
                .as_object()
                .and_then(|m| m.iter().find(|(k, _)| eq_ignore_case(k, &subject)))
                .map(|(_, v)| v);
            for (rule_order, value) in configured
                .and_then(Value::as_array)
                .into_iter()
                .flatten()
                .enumerate()
            {
                let expression = value.as_str().unwrap_or("").trim();
                if expression.is_empty() {
                    continue;
                }
                let mut terms = Vec::new();
                let code = super::compile(expression, &mut terms)
                    .unwrap_or_else(|| vec![super::Op::Term(usize::MAX)]);
                rules.push(Rule {
                    subject: subject.clone(),
                    expression: expression.to_owned(),
                    terms,
                    code,
                    subject_order,
                    rule_order,
                });
            }
        }
        let mut scopes = HashMap::new();
        if let Some(flat) = ci_get(settings, "ManualSubjects").and_then(Value::as_object) {
            for (key, value) in flat {
                if let Some(s) = normalized(value.as_str()) {
                    scopes.insert(key.clone(), vec![(i64::MIN, Some(s))]);
                }
            }
        }
        if let Some(timelines) = ci_get(settings, "ManualSubjectScopes").and_then(Value::as_object)
        {
            for (key, value) in timelines {
                let mut entries = Vec::new();
                for item in value.as_array().into_iter().flatten() {
                    let at = parse_time(field(item, "EffectiveFrom"))?;
                    entries.push((
                        at,
                        normalized(ci_get(item, "Subject").and_then(Value::as_str)),
                    ));
                }
                if !entries.is_empty() {
                    entries.sort_by_key(|x| x.0);
                    scopes.insert(key.clone(), entries);
                }
            }
        }
        self.rules = rules;
        self.scopes = scopes;
        self.scope_index.clear();
        for key in self.scopes.keys() {
            let process = key
                .split_once('|')
                .map(|(process, _)| process)
                .unwrap_or("");
            let indexed = self.scope_index.entry(process.to_uppercase()).or_default();
            indexed.push(key.clone());
        }
        Ok(())
    }
    fn resolve(&mut self, row: &Row) -> Resolution {
        if let Some(subject) = row
            .manual_subject
            .as_deref()
            .and_then(|s| s.strip_prefix(SNAPSHOT))
        {
            return Resolution {
                subject: Some(subject.to_owned()),
                source: "stored",
                rule: None,
            };
        }
        let cache_key = (row.process_name.clone(), row.window_title.clone());
        let resolution_key = (cache_key.0.clone(), cache_key.1.clone(), row.start);
        if let Some(value) = self.resolution_cache.get(&resolution_key) {
            return value.clone();
        }
        let scope_key = if let Some(cached) = self.scope_key_cache.get(&cache_key) {
            cached.clone()
        } else {
            let key = format!("{}|{}", row.process_name, row.window_title);
            let process = row.process_name.to_uppercase();
            let found = self
                .scopes
                .get(&key)
                .map(|_| key.clone())
                .or_else(|| {
                    self.scope_index.get(&process).and_then(|candidates| {
                        candidates
                            .iter()
                            .find(|stored| eq_ignore_case(stored, &key))
                            .cloned()
                    })
                })
                .or_else(|| {
                    self.scopes
                        .keys()
                        .find(|stored| eq_ignore_case(stored, &key))
                        .cloned()
                });
            if self.scope_key_cache.len() >= 50000 {
                self.scope_key_cache.clear();
            }
            self.scope_key_cache
                .insert(cache_key.clone(), found.clone());
            found
        };
        if let Some(scope_key) = scope_key {
            let subject =
                if let Some(cached) = self.scope_cache.get(&(scope_key.clone(), row.start)) {
                    cached.clone()
                } else {
                    let subject = self
                        .scopes
                        .get(&scope_key)
                        .and_then(|timeline| {
                            timeline
                                .iter()
                                .rev()
                                .find(|(effective, _)| *effective <= row.start)
                        })
                        .and_then(|(_, subject)| subject.clone());
                    if self.scope_cache.len() >= 100000 {
                        self.scope_cache.clear();
                    }
                    self.scope_cache
                        .insert((scope_key.clone(), row.start), subject.clone());
                    subject
                };
            if let Some(subject) = subject {
                let result = Resolution {
                    subject: Some(subject),
                    source: "manual",
                    rule: None,
                };
                if self.resolution_cache.len() >= 100000 {
                    self.resolution_cache.clear();
                }
                self.resolution_cache.insert(resolution_key, result.clone());
                return result;
            }
        }
        if let Some(value) = self.keyword_cache.get(&cache_key) {
            if self.resolution_cache.len() >= 100000 {
                self.resolution_cache.clear();
            }
            self.resolution_cache.insert(resolution_key, value.clone());
            return value.clone();
        }
        let title = row.window_title.trim();
        let mut winner: Option<(RuleScore, Resolution)> = None;
        let mut expression_scratch = Vec::new();
        let mut term_bits = Vec::new();
        let mut raw_terms = Vec::new();
        let mut lengths = Vec::new();
        for rule in &self.rules {
            term_bits.clear();
            term_bits.extend(rule.terms.iter().map(|term| {
                (!term.is_empty() && (contains(&row.process_name, term) || contains(title, term)))
                    as u8
            }));
            expression_scratch.clear();
            if !super::evaluate(&rule.code, &term_bits, &mut expression_scratch) {
                continue;
            }
            raw_terms.clear();
            raw_terms.extend(
                rule.expression
                    .split(super::is_operator)
                    .map(str::trim)
                    .filter(|s| !s.is_empty()),
            );
            lengths.clear();
            lengths.extend(
                raw_terms
                    .iter()
                    .filter(|term| contains(&row.process_name, term) || contains(title, term))
                    .map(|term| term.encode_utf16().count()),
            );
            let longest = lengths.iter().copied().max().unwrap_or(0);
            let text_len = if rule.expression.contains(['*', '＊', '&']) {
                lengths.iter().sum()
            } else {
                longest
            };
            let score = (
                text_len,
                longest,
                raw_terms.len(),
                rule.expression.encode_utf16().count(),
                std::cmp::Reverse(rule.subject_order),
                std::cmp::Reverse(rule.rule_order),
            );
            if winner.as_ref().is_none_or(|(best, _)| score > *best) {
                winner = Some((
                    score,
                    Resolution {
                        subject: normalized(Some(&rule.subject)),
                        source: "keyword",
                        rule: Some(rule.expression.clone()),
                    },
                ));
            }
        }
        let result = winner.map(|(_, r)| r).unwrap_or(Resolution {
            subject: None,
            source: "none",
            rule: None,
        });
        if self.keyword_cache.len() >= 50000 {
            self.keyword_cache.clear();
        }
        self.keyword_cache.insert(cache_key, result.clone());
        if self.resolution_cache.len() >= 100000 {
            self.resolution_cache.clear();
        }
        self.resolution_cache.insert(resolution_key, result.clone());
        result
    }
    fn subject_group(&self, filter: &str) -> HashSet<String> {
        let mut out = HashSet::new();
        out.insert(filter.to_owned());
        for major in array(&self.settings, "SubjectDefinitions") {
            let major_match = eq_ignore_case(field(major, "Name"), filter);
            if major_match {
                for child in array(major, "Children") {
                    if let Some(s) = child.as_str() {
                        out.insert(s.to_owned());
                    }
                }
            }
            for parent in array(major, "Parents") {
                if major_match {
                    out.insert(field(parent, "Name").to_owned());
                }
                if major_match || eq_ignore_case(field(parent, "Name"), filter) {
                    for child in array(parent, "Children") {
                        if let Some(s) = child.as_str() {
                            out.insert(s.to_owned());
                        }
                    }
                }
            }
        }
        out
    }
    fn matches_subject(&self, subject: Option<&str>, term: &str) -> bool {
        if term.eq_ignore_ascii_case("NULL") {
            return subject.is_none_or(str::is_empty);
        }
        let Some(subject) = subject else {
            return false;
        };
        let linked = self.subject_group(term);
        let known = array(&self.settings, "SubjectDefinitions")
            .iter()
            .any(|major| {
                eq_ignore_case(field(major, "Name"), term)
                    || array(major, "Children")
                        .iter()
                        .any(|c| c.as_str().is_some_and(|s| eq_ignore_case(s, term)))
                    || array(major, "Parents").iter().any(|parent| {
                        eq_ignore_case(field(parent, "Name"), term)
                            || array(parent, "Children")
                                .iter()
                                .any(|c| c.as_str().is_some_and(|s| eq_ignore_case(s, term)))
                    })
            });
        if known {
            linked.iter().any(|s| eq_ignore_case(s, subject))
        } else {
            contains(subject, term)
        }
    }
    fn filtered(
        &mut self,
        query: &HashMap<String, String>,
        start: i64,
        end: i64,
        at: i64,
    ) -> Vec<(Arc<Row>, Resolution)> {
        let title = Expression::new(query.get("q").map(String::as_str).unwrap_or(""));
        let subject = Expression::new(query.get("subjectQuery").map(String::as_str).unwrap_or(""));
        let filter_name = query.get("subject").filter(|s| !s.is_empty()).cloned();
        let filter = filter_name.as_deref().map(|s| self.subject_group(s));
        let mode = query.get("mode").map(String::as_str).unwrap_or("all");
        let mut result = Vec::new();
        let candidates: Vec<Arc<Row>> = self
            .rows
            .values()
            .filter(|r| r.start < end && r.end.unwrap_or(at) > start)
            .cloned()
            .collect();
        for row in candidates {
            let needs_resolution = filter.is_some() || !subject.empty || mode == "subject";
            let resolution = if needs_resolution {
                self.resolve(&row)
            } else {
                Resolution::default()
            };
            if let Some(group) = &filter
                && !resolution
                    .subject
                    .as_ref()
                    .is_some_and(|s| group.iter().any(|g| eq_ignore_case(g, s)))
            {
                // Parent classifications are represented by their own label; the group set
                // contains the major and all descendants, so this branch should only reject
                // genuinely unrelated subjects.
                continue;
            }
            if !title.matches(|term| match mode {
                "subject" => self.matches_subject(resolution.subject.as_deref(), term),
                "process" => contains(&row.process_name, term),
                _ => contains(&row.window_title, term),
            }) {
                continue;
            }
            if !subject.matches(|term| self.matches_subject(resolution.subject.as_deref(), term)) {
                continue;
            }
            result.push((row, resolution));
        }
        result
    }
    fn parallel_for(&mut self, id: &str) -> Result<Value, String> {
        if let Some(value) = self.parallel.get(id) {
            return Ok(value.clone());
        }
        let text: Option<String> = self
            .connection
            .query_row(
                "SELECT ParallelActivitiesJson FROM UsageSessions WHERE Id=?1 AND IsDeleted=0",
                params![id],
                |r| r.get(0),
            )
            .optional()
            .map_err(|e| e.to_string())?
            .flatten();
        let value = text
            .and_then(|s| serde_json::from_str::<Value>(&s).ok())
            .filter(Value::is_array)
            .unwrap_or(json!([]));
        if self.parallel.len() > 20000 {
            self.parallel.clear();
        }
        self.parallel.insert(id.to_owned(), value.clone());
        Ok(value)
    }
    fn ranking_values(
        &mut self,
        query: &HashMap<String, String>,
        start: i64,
        end: i64,
        at: i64,
        kind: &str,
    ) -> Result<Vec<Value>, String> {
        let records = self.filtered(query, start, end, at);
        self.ranking_records(records, start, end, at, kind)
    }
    fn ranking_records(
        &mut self,
        records: Vec<(Arc<Row>, Resolution)>,
        start: i64,
        end: i64,
        at: i64,
        kind: &str,
    ) -> Result<Vec<Value>, String> {
        let mut buckets: Vec<(String, i64, usize, f64)> = Vec::new();
        let mut exact_indexes: HashMap<String, usize> = HashMap::new();
        let mut folded_indexes: HashMap<String, usize> = HashMap::new();
        let mut parallel_by_id = HashMap::new();
        if kind == "process" && !records.is_empty() {
            let missing = records
                .iter()
                .map(|(row, _)| row.id.as_str())
                .filter(|id| !self.parallel.contains_key(*id))
                .collect::<Vec<_>>();
            for chunk in missing.chunks(800) {
                if chunk.is_empty() {
                    continue;
                }
                let placeholders = (1..=chunk.len())
                    .map(|i| format!("?{i}"))
                    .collect::<Vec<_>>()
                    .join(",");
                let sql = format!(
                    "SELECT Id,ParallelActivitiesJson FROM UsageSessions WHERE IsDeleted=0 AND Id IN ({placeholders})"
                );
                let mut statement = self
                    .connection
                    .prepare(&sql)
                    .map_err(|error| error.to_string())?;
                let mut rows = statement
                    .query(params_from_iter(chunk.iter()))
                    .map_err(|error| error.to_string())?;
                while let Some(row) = rows.next().map_err(|error| error.to_string())? {
                    let id: String = row.get(0).map_err(|error| error.to_string())?;
                    let text: Option<String> = row.get(1).map_err(|error| error.to_string())?;
                    let activities = text
                        .and_then(|text| serde_json::from_str::<Value>(&text).ok())
                        .filter(Value::is_array)
                        .unwrap_or_else(|| json!([]));
                    self.parallel.insert(id.clone(), activities.clone());
                    parallel_by_id.insert(id, activities);
                }
            }
            for (row, _) in &records {
                if let Some(value) = self.parallel.get(&row.id) {
                    parallel_by_id.insert(row.id.clone(), value.clone());
                } else {
                    parallel_by_id.insert(row.id.clone(), json!([]));
                }
            }
        }
        let add_bucket = |buckets: &mut Vec<(String, i64, usize, f64)>,
                          exact_indexes: &mut HashMap<String, usize>,
                          folded_indexes: &mut HashMap<String, usize>,
                          key: &str,
                          exact: bool| {
            if exact {
                if let Some(index) = exact_indexes.get(key) {
                    return *index;
                }
                let index = buckets.len();
                buckets.push((key.to_owned(), 0, 0, 0.0));
                exact_indexes.insert(key.to_owned(), index);
                return index;
            }
            if let Some(index) = folded_indexes.get(key) {
                return *index;
            }
            if let Some(index) = folded_indexes
                .iter()
                .find(|(existing, _)| eq_ignore_case(existing, key))
                .map(|(_, index)| *index)
            {
                folded_indexes.insert(key.to_owned(), index);
                return index;
            }
            let index = buckets.len();
            buckets.push((key.to_owned(), 0, 0, 0.0));
            folded_indexes.insert(key.to_owned(), index);
            index
        };
        for (row, _) in records {
            let key = match kind {
                "title" => {
                    if row.window_title.trim().is_empty() {
                        "未命名窗口".to_owned()
                    } else {
                        row.window_title.trim().to_owned()
                    }
                }
                "subject" => self.resolve(&row).subject.unwrap_or_default(),
                _ => row.process_name.clone(),
            };
            if key.is_empty() {
                continue;
            }
            let title_exact = kind == "title";
            let index = add_bucket(
                &mut buckets,
                &mut exact_indexes,
                &mut folded_indexes,
                &key,
                title_exact,
            );
            let ticks = overlap(&row, start, end, at);
            buckets[index].1 += ticks;
            buckets[index].2 += 1;
            if kind == "process" {
                let duration = row.end.unwrap_or(at) - row.start;
                if duration > 0
                    && ticks > 0
                    && let Some(activities) = parallel_by_id.get(&row.id)
                {
                    for activity in activities.as_array().into_iter().flatten() {
                        let process = field(activity, "ProcessName");
                        let seconds = parse_duration(field(activity, "ObservedDuration"));
                        if process.is_empty() || seconds <= 0.0 {
                            continue;
                        }
                        let parallel_index = add_bucket(
                            &mut buckets,
                            &mut exact_indexes,
                            &mut folded_indexes,
                            process,
                            false,
                        );
                        buckets[parallel_index].3 += seconds * ticks as f64 / duration as f64;
                    }
                }
            }
        }
        buckets.sort_by(|a, b| {
            (b.1 as f64 / TICKS_SECOND as f64 + b.3)
                .total_cmp(&(a.1 as f64 / TICKS_SECOND as f64 + a.3))
                .then_with(|| a.0.cmp(&b.0))
        });
        Ok(buckets.into_iter().map(|(key,ticks,count,parallel)|json!({"key":key,"seconds":ticks as f64/TICKS_SECOND as f64,"sessionCount":count,"parallelSeconds":parallel})).collect())
    }
    fn subject_path(&self, subject: &str) -> Vec<String> {
        for major in array(&self.settings, "SubjectDefinitions") {
            let major_name = field(major, "Name");
            if eq_ignore_case(major_name, subject) {
                return vec![major_name.to_owned()];
            }
            for child in array(major, "Children") {
                if child.as_str().is_some_and(|s| eq_ignore_case(s, subject)) {
                    return vec![major_name.to_owned(), subject.to_owned()];
                }
            }
            for parent in array(major, "Parents") {
                let parent_name = field(parent, "Name");
                if eq_ignore_case(parent_name, subject) {
                    return vec![major_name.to_owned(), parent_name.to_owned()];
                }
                for child in array(parent, "Children") {
                    if child.as_str().is_some_and(|s| eq_ignore_case(s, subject)) {
                        return vec![
                            major_name.to_owned(),
                            parent_name.to_owned(),
                            subject.to_owned(),
                        ];
                    }
                }
            }
        }
        vec!["已删除分类".to_owned(), subject.to_owned()]
    }
    fn subject_tree(&self, buckets: &[Value]) -> Value {
        fn add(nodes: &mut Vec<Value>, path: &[String], seconds: f64, count: u64) {
            if path.is_empty() {
                return;
            }
            let index = nodes
                .iter()
                .position(|n| {
                    n["name"]
                        .as_str()
                        .is_some_and(|s| eq_ignore_case(s, &path[0]))
                })
                .unwrap_or_else(|| {
                    nodes
                        .push(json!({"name":path[0],"seconds":0.0,"sessionCount":0,"children":[]}));
                    nodes.len() - 1
                });
            nodes[index]["seconds"] =
                json!(nodes[index]["seconds"].as_f64().unwrap_or(0.0) + seconds);
            nodes[index]["sessionCount"] =
                json!(nodes[index]["sessionCount"].as_u64().unwrap_or(0) + count);
            if path.len() > 1 {
                add(
                    nodes[index]["children"].as_array_mut().unwrap(),
                    &path[1..],
                    seconds,
                    count,
                );
            }
        }
        fn sort(nodes: &mut [Value]) {
            nodes.sort_by(|a, b| {
                b["seconds"]
                    .as_f64()
                    .unwrap_or(0.0)
                    .total_cmp(&a["seconds"].as_f64().unwrap_or(0.0))
            });
            for node in nodes {
                sort(node["children"].as_array_mut().unwrap());
            }
        }
        let mut roots = Vec::new();
        for row in buckets {
            add(
                &mut roots,
                &self.subject_path(row["key"].as_str().unwrap_or("")),
                row["seconds"].as_f64().unwrap_or(0.0),
                row["sessionCount"].as_u64().unwrap_or(0),
            );
        }
        sort(&mut roots);
        json!(roots)
    }
    fn active_session(
        &mut self,
        query: &HashMap<String, String>,
        at: i64,
    ) -> Result<Value, String> {
        let active: Option<(Row, Option<String>, Option<String>)> = {
            let mut statement=self.connection.prepare("SELECT Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject,ParallelActivitiesJson,LastCapturedAt FROM ActiveSession WHERE SingletonId=1").map_err(|e|e.to_string())?;
            let mut cursor = statement.query([]).map_err(|e| e.to_string())?;
            if let Some(row) = cursor.next().map_err(|e| e.to_string())? {
                Some((
                    decode_row(row).map_err(|e| e.to_string())?,
                    row.get(6).map_err(|e| e.to_string())?,
                    row.get(7).map_err(|e| e.to_string())?,
                ))
            } else {
                None
            }
        };
        let Some((row, parallel, captured)) = active else {
            return Ok(Value::Null);
        };
        let Some(last) = captured.as_deref().map(parse_time).transpose()? else {
            return Ok(Value::Null);
        };
        if at - last > 5 * TICKS_SECOND {
            return Ok(Value::Null);
        }
        let resolution = self.resolve(&row);
        if let Some(filter) = query.get("subject").filter(|s| !s.is_empty()) {
            let group = self.subject_group(filter);
            if !resolution
                .subject
                .as_ref()
                .is_some_and(|s| group.iter().any(|g| eq_ignore_case(g, s)))
            {
                return Ok(Value::Null);
            }
        }
        let mut value = serde_json::to_value(&row).map_err(|e| e.to_string())?;
        value["manualSubject"] = json!(resolution.subject);
        value["subjectSource"] = json!(resolution.source);
        value["matchedKeywordRule"] = json!(resolution.rule);
        value["lastCapturedAt"] = json!(captured);
        value["durationSeconds"] = json!((at - row.start).max(0) as f64 / TICKS_SECOND as f64);
        value["isRunning"] = json!(row.end.is_none());
        let activities = parallel
            .and_then(|s| serde_json::from_str::<Value>(&s).ok())
            .unwrap_or(json!([]));
        value["parallelActivities"] = json!(
            activities
                .as_array()
                .into_iter()
                .flatten()
                .map(parallel_json)
                .collect::<Vec<_>>()
        );
        Ok(value)
    }

    fn row_json(&mut self, row: &Row, start: i64, end: i64, at: i64) -> Result<Value, String> {
        let resolution = self.resolve(row);
        let parallel = self.parallel_for(&row.id)?;
        let mut output = serde_json::to_value(row).map_err(|e| e.to_string())?;
        output["manualSubject"] = json!(resolution.subject);
        output["subjectSource"] = json!(resolution.source);
        output["matchedKeywordRule"] = json!(resolution.rule);
        output["durationSeconds"] =
            json!(overlap(row, start, end, at) as f64 / TICKS_SECOND as f64);
        output["isRunning"] = json!(row.end.is_none());
        output["parallelActivities"] = json!(
            parallel
                .as_array()
                .into_iter()
                .flatten()
                .map(parallel_json)
                .collect::<Vec<_>>()
        );
        Ok(output)
    }
    fn range_summary_sql(
        &mut self,
        from: NaiveDate,
        to: NaiveDate,
        at: i64,
    ) -> Result<Value, String> {
        let start = day_start(from);
        let end = day_start(to) + TICKS_DAY;
        let start_text = format!("{}T04:00:00", from);
        let end_text = format!("{}T04:00:00", to + Duration::days(1));
        let mut statement = self
            .connection
            .prepare("SELECT Id,ProcessName,WindowTitle,StartTime,EndTime,ManualSubject FROM UsageSessions WHERE IsDeleted=0 AND StartTime < ?1 AND (EndTime > ?2 OR EndTime IS NULL)")
            .map_err(|error| error.to_string())?;
        let rows = statement
            .query_map(params![end_text, start_text], decode_row)
            .map_err(|error| error.to_string())?
            .filter_map(Result::ok)
            .filter(|row| row.start < end && row.end.unwrap_or(at) > start)
            .map(|row| (Arc::new(row), Resolution::default()))
            .collect::<Vec<_>>();
        drop(statement);
        let daily = daily_values(rows.iter().map(|(row, _)| row.as_ref()), start, end, at);
        let seconds = rows
            .iter()
            .map(|(row, _)| overlap(row, start, end, at))
            .sum::<i64>() as f64
            / TICKS_SECOND as f64;
        let process_count = rows
            .iter()
            .map(|(row, _)| row.process_name.to_uppercase())
            .collect::<HashSet<_>>()
            .len();
        let session_count = rows.len();
        let ranking = self
            .ranking_records(rows, start, end, at, "process")?
            .into_iter()
            .take(10)
            .collect::<Vec<_>>();
        Ok(json!({
            "from": from.to_string(),
            "to": to.to_string(),
            "seconds": seconds,
            "trackedDays": daily.values().filter(|value| **value > 0).count(),
            "sessionCount": session_count,
            "processCount": process_count,
            "daily": (0..=(to - from).num_days()).map(|index| {
                let day = from + Duration::days(index);
                json!({"date": day.to_string(), "seconds": daily.get(&day.to_string()).copied().unwrap_or(0) as f64 / TICKS_SECOND as f64})
            }).collect::<Vec<_>>(),
            "ranking": ranking,
        }))
    }

    pub fn handle(&mut self, path: &str, query: &HashMap<String, String>) -> Result<Value, String> {
        if path == "/health" {
            return Ok(
                json!({"core":"rust","version":env!("CARGO_PKG_VERSION"),"pid":std::process::id(),"dataVersion":self.version}),
            );
        }
        if query.values().any(|value| value.len() > 4096) {
            return Err("Query value exceeds 4096 bytes".to_owned());
        }
        self.refresh()?;
        let at = now();
        let date = query_date(query, "date")?.unwrap_or_else(business_today);
        match path {
            "/search" => {
                let range_from = query_date(query, "rangeFrom")?;
                let range_to = query_date(query, "rangeTo")?;
                if range_from.is_some() != range_to.is_some() {
                    return Err("Both range boundaries are required".to_owned());
                }
                let ranged = range_from.zip(range_to);
                let all = query.get("allHistory").is_some_and(|v| v == "true");
                let (start, end) = if let Some((a, b)) = ranged {
                    if a > b {
                        return Err("Invalid date range".to_owned());
                    }
                    (day_start(a), day_start(b) + TICKS_DAY)
                } else if all {
                    (i64::MIN / 2, at)
                } else {
                    (day_start(date), day_start(date) + TICKS_DAY)
                };
                let mut matched = self.filtered(query, start, end, at);
                let total_ticks: i64 = matched
                    .iter()
                    .map(|(r, _)| overlap(r, start, end, at))
                    .sum();
                let total = matched.len();
                matched.sort_unstable_by(|(a, _), (b, _)| {
                    b.start.cmp(&a.start).then_with(|| b.id.cmp(&a.id))
                });
                let skip = query
                    .get("skip")
                    .and_then(|s| s.parse::<usize>().ok())
                    .unwrap_or(0);
                let take = query
                    .get("take")
                    .and_then(|s| s.parse::<usize>().ok())
                    .unwrap_or(50)
                    .clamp(1, 200);
                let selected: Vec<_> = matched
                    .into_iter()
                    .skip(skip)
                    .take(take)
                    .map(|(r, _)| r)
                    .collect();
                let page_ticks: i64 = selected.iter().map(|r| overlap(r, start, end, at)).sum();
                let running = selected.iter().filter(|r| r.end.is_none()).count();
                let items = selected
                    .iter()
                    .map(|row| self.row_json(row, start, end, at))
                    .collect::<Result<Vec<_>, _>>()?;
                Ok(
                    json!({"items":items,"totalCount":total,"totalDurationSeconds":total_ticks as f64/TICKS_SECOND as f64,"pageDurationSeconds":page_ticks as f64/TICKS_SECOND as f64,"runningCount":running,"dataVersion":self.version}),
                )
            }
            "/overview" => {
                let end = day_start(date) + TICKS_DAY;
                let now = now();
                let cache_key = format!(
                    "{}|{}",
                    date,
                    query.get("subject").map(String::as_str).unwrap_or("")
                );
                let cache_allowed = self.rows.values().all(|row| row.end.is_some());
                let summary = if cache_allowed
                    && let Some(value) = self.overview_cache.get(&cache_key)
                {
                    value.clone()
                } else {
                    let first = self
                        .rows
                        .values()
                        .map(|r| r.start)
                        .min()
                        .unwrap_or(day_start(date));
                    let week = date - Duration::days(date.weekday().num_days_from_monday() as i64);
                    let month = date.with_day(1).unwrap();
                    let selected = self.filtered(query, i64::MIN / 2, end, now);
                    let sum = |start| {
                        selected
                            .iter()
                            .map(|(r, _)| overlap(r, start, end, now))
                            .sum::<i64>() as f64
                            / TICKS_SECOND as f64
                    };
                    let total_ticks = selected
                        .iter()
                        .map(|(r, _)| overlap(r, i64::MIN / 2, now, now))
                        .sum::<i64>();
                    let daily =
                        daily_values(selected.iter().map(|(r, _)| r.as_ref()), first, end, now);
                    let result = json!({"date":date.to_string(),"todaySeconds":sum(day_start(date)),"weekSeconds":sum(day_start(week)),"monthSeconds":sum(day_start(month)),"totalSeconds":total_ticks as f64/TICKS_SECOND as f64,"trackedDays":daily.values().filter(|v|**v>0).count(),"sessionCount":selected.len(),"earliestDate":self.rows.values().min_by_key(|r|r.start).map(|r|r.start_time[..10].to_owned()),"databaseSizeMb":std::fs::metadata(&self.database_path).map(|m|m.len()as f64/(1024.0*1024.0)).unwrap_or(0.0)});
                    if cache_allowed {
                        if self.overview_cache.len() >= 64 {
                            self.overview_cache.clear();
                        }
                        self.overview_cache.insert(cache_key, result.clone());
                    }
                    result
                };
                let active = self.active_session(query, at)?;
                let mut result = summary;
                result["active"] = active;
                Ok(result)
            }
            "/daily" => {
                let days = query
                    .get("days")
                    .and_then(|s| s.parse::<i64>().ok())
                    .unwrap_or(30)
                    .clamp(1, 365);
                let to = business_today();
                let from = to - Duration::days(days - 1);
                let cache_key = format!(
                    "{}|{}",
                    days,
                    query.get("subject").map(String::as_str).unwrap_or("")
                );
                let cache_allowed = self.rows.values().all(|row| row.end.is_some());
                if cache_allowed && let Some(value) = self.daily_cache.get(&cache_key) {
                    return Ok(value.clone());
                }
                let records = self.filtered(query, day_start(from), day_start(to) + TICKS_DAY, at);
                let totals = daily_values(
                    records.iter().map(|(r, _)| r.as_ref()),
                    day_start(from),
                    day_start(to) + TICKS_DAY,
                    at,
                );
                let value = json!((0..days).map(|i|{let day=from+Duration::days(i);json!({"date":day.to_string(),"seconds":totals.get(&day.to_string()).copied().unwrap_or(0)as f64/TICKS_SECOND as f64})}).collect::<Vec<_>>());
                if cache_allowed {
                    if self.daily_cache.len() >= 64 {
                        self.daily_cache.clear();
                    }
                    self.daily_cache.insert(cache_key, value.clone());
                }
                Ok(value)
            }
            "/ranking" => {
                let kind = query.get("type").map(String::as_str).unwrap_or("process");
                let summary_key = format!(
                    "{}|{}|{}",
                    date,
                    kind,
                    query.get("subject").map(String::as_str).unwrap_or("")
                );
                let cache_allowed = self.rows.values().all(|row| row.end.is_some());
                let values =
                    if cache_allowed && let Some(value) = self.ranking_cache.get(&summary_key) {
                        value.clone()
                    } else {
                        let values = self.ranking_values(
                            query,
                            day_start(date),
                            day_start(date) + TICKS_DAY,
                            at,
                            kind,
                        )?;
                        if cache_allowed {
                            if self.ranking_cache.len() >= 96 {
                                self.ranking_cache.clear();
                            }
                            self.ranking_cache.insert(summary_key, values.clone());
                        }
                        values
                    };
                let limit = query
                    .get("top")
                    .and_then(|s| s.parse::<usize>().ok())
                    .unwrap_or(100)
                    .clamp(1, 100);
                Ok(json!(values.into_iter().take(limit).collect::<Vec<_>>()))
            }
            "/subject-tree" => {
                let values = self.ranking_values(
                    query,
                    day_start(date),
                    day_start(date) + TICKS_DAY,
                    at,
                    "subject",
                )?;
                Ok(self.subject_tree(&values))
            }
            "/stats-summary" => {
                let kind = query.get("kind").map(String::as_str).unwrap_or("process");
                let values = self.ranking_values(
                    query,
                    day_start(date),
                    day_start(date) + TICKS_DAY,
                    at,
                    kind,
                )?;
                let total = values
                    .iter()
                    .map(|v| v["seconds"].as_f64().unwrap_or(0.0))
                    .sum::<f64>();
                let parallel = values
                    .iter()
                    .map(|v| v["parallelSeconds"].as_f64().unwrap_or(0.0))
                    .sum::<f64>();
                let count = values
                    .iter()
                    .map(|v| v["sessionCount"].as_u64().unwrap_or(0))
                    .sum::<u64>();
                let tree = if kind == "subject" {
                    self.subject_tree(&values)
                } else {
                    json!([])
                };
                let group_count = if kind == "subject" {
                    tree.as_array().map_or(0, Vec::len)
                } else {
                    values.len()
                };
                Ok(
                    json!({"rows":values,"tree":tree,"totalSeconds":total,"totalParallelSeconds":parallel,"sessionCount":count,"groupCount":group_count}),
                )
            }
            "/range-summary" => {
                let mut from = query_date(query, "from")?.unwrap_or_else(business_today);
                let mut to = query_date(query, "to")?.unwrap_or_else(business_today);
                if to < from {
                    std::mem::swap(&mut from, &mut to);
                }
                if (to - from).num_days() > 3650 {
                    return Err("Range exceeds ten years".to_owned());
                }
                if query.get("q").is_none_or(|value| value.is_empty())
                    && query
                        .get("subjectQuery")
                        .is_none_or(|value| value.is_empty())
                    && query.get("subject").is_none_or(|value| value.is_empty())
                {
                    return self.range_summary_sql(from, to, at);
                }
                let start = day_start(from);
                let end = day_start(to) + TICKS_DAY;
                let selected = self.filtered(query, start, end, at);
                let daily = daily_values(selected.iter().map(|(r, _)| r.as_ref()), start, end, at);
                let seconds = selected
                    .iter()
                    .map(|(r, _)| overlap(r, start, end, at))
                    .sum::<i64>() as f64
                    / TICKS_SECOND as f64;
                let processes: HashSet<_> = selected
                    .iter()
                    .map(|(r, _)| r.process_name.to_uppercase())
                    .collect();
                let session_count = selected.len();
                let ranking = self.ranking_records(selected, start, end, at, "process")?;
                Ok(
                    json!({"from":from.to_string(),"to":to.to_string(),"seconds":seconds,"trackedDays":daily.values().filter(|v|**v>0).count(),"sessionCount":session_count,"processCount":processes.len(),"daily":(0..=(to-from).num_days()).map(|i|{let d=from+Duration::days(i);json!({"date":d.to_string(),"seconds":daily.get(&d.to_string()).copied().unwrap_or(0)as f64/TICKS_SECOND as f64})}).collect::<Vec<_>>(),"ranking":ranking.into_iter().take(10).collect::<Vec<_>>()}),
                )
            }
            "/distribution" => {
                let mut from = query_date(query, "from")?
                    .unwrap_or_else(|| business_today() - Duration::days(13));
                let mut to = query_date(query, "to")?.unwrap_or_else(business_today);
                if to < from {
                    std::mem::swap(&mut from, &mut to);
                }
                if (to - from).num_days() > 120 {
                    from = to - Duration::days(120);
                }
                let start = day_start(from);
                let end = day_start(to) + TICKS_DAY;
                let total_count = self
                    .rows
                    .values()
                    .filter(|r| r.start < end && r.end.unwrap_or(at) > start)
                    .count();
                let selected = self.filtered(query, start, end, at);
                let ticks = selected
                    .iter()
                    .map(|(r, _)| overlap(r, start, end, at))
                    .sum::<i64>();
                let running = selected.iter().filter(|(r, _)| r.end.is_none()).count();
                let daily = daily_values(selected.iter().map(|(r, _)| r.as_ref()), start, end, at);
                let session_count = selected.len();
                let (chart_rows, mut sessions) = build_chart_rows(
                    &selected,
                    from,
                    to,
                    query
                        .get("mergeMode")
                        .map(String::as_str)
                        .unwrap_or("process"),
                    at,
                );
                // Only resolve tooltip metadata for sessions referenced by visible merged segments.
                for session in &mut sessions {
                    if let Some(row) = session["id"]
                        .as_str()
                        .and_then(|id| self.rows.get(id))
                        .cloned()
                    {
                        session["manualSubject"] = json!(self.resolve(&row).subject);
                    }
                }
                Ok(
                    json!({"formatVersion":2,"dates":(0..=(to-from).num_days()).map(|i|(from+Duration::days(i)).to_string()).collect::<Vec<_>>(),"summary":{"totalSeconds":ticks as f64/TICKS_SECOND as f64,"sessionCount":session_count,"totalSessionCount":total_count,"runningCount":running},"daily":daily.into_iter().map(|(date,ticks)|json!({"date":date,"seconds":ticks as f64/TICKS_SECOND as f64})).collect::<Vec<_>>(),"chartRows":chart_rows,"sessions":sessions,"mergeMode":query.get("mergeMode").map(String::as_str).unwrap_or("process"),"subject":query.get("subject"),"dataVersion":self.version}),
                )
            }
            _ => Err("Unknown statistics route".to_owned()),
        }
    }
}
fn build_chart_rows(
    sessions: &[(Arc<Row>, Resolution)],
    from: NaiveDate,
    to: NaiveDate,
    mode: &str,
    at: i64,
) -> (Vec<Value>, Vec<Value>) {
    let day_count = (to - from).num_days() as usize;
    let range_start = day_start(from);
    let range_end = day_start(to) + TICKS_DAY;
    let mut buckets: Vec<Vec<(i64, i64, &Row, &Resolution)>> =
        (0..=day_count).map(|_| Vec::new()).collect();

    for (row, resolution) in sessions {
        let mut cursor = row.start.max(range_start);
        let stop = row.end.unwrap_or(at).min(range_end);
        while cursor < stop {
            let Some(stamp) = chrono::DateTime::from_timestamp(cursor.div_euclid(TICKS_SECOND), 0)
            else {
                break;
            };
            let date = (stamp.naive_utc() - Duration::hours(4)).date();
            let offset = (date - from).num_days();
            if offset < 0 || offset > day_count as i64 {
                break;
            }
            let finish = (day_start(date) + TICKS_DAY).min(stop);
            if finish <= cursor {
                break;
            }
            buckets[offset as usize].push((cursor, finish, row.as_ref(), resolution));
            cursor = finish;
        }
    }

    let mut referenced_sessions = HashSet::new();
    let mut session_details = Vec::new();
    let rows = buckets
        .into_iter()
        .enumerate()
        .map(|(offset, mut segments)| {
            let date = from + Duration::days(offset as i64);
            let start = day_start(date);
            segments.sort_by_key(|segment| segment.0);
            let mut merged: Vec<(i64, i64, &Row, &Resolution)> = Vec::new();
            for segment in segments {
                let can_merge = mode != "exact"
                    && merged.last().is_some_and(|previous| {
                        segment.0 <= previous.1 + 21 * TICKS_SECOND
                            && (mode == "continuous"
                                || previous.2.process_name == segment.2.process_name)
                    });
                if can_merge {
                    let last = merged.last_mut().unwrap();
                    last.1 = last.1.max(segment.1);
                } else {
                    merged.push(segment);
                }
            }
            let seconds = merged
                .iter()
                .map(|segment| segment.1 - segment.0)
                .sum::<i64>() as f64
                / TICKS_SECOND as f64;
            let segments = merged
                .into_iter()
                .map(|(begin, finish, row, resolution)| {
                    if referenced_sessions.insert(row.id.as_str()) {
                        session_details.push(json!({
                            "id": row.id,
                            "processName": row.process_name,
                            "windowTitle": row.window_title,
                            "manualSubject": resolution.subject
                        }));
                    }
                    json!({
                        "sessionId": row.id,
                        "startMin": (begin - start) as f64 / (TICKS_SECOND * 60) as f64,
                        "endMin": (finish - start) as f64 / (TICKS_SECOND * 60) as f64
                    })
                })
                .collect::<Vec<_>>();
            json!({"date": date.to_string(), "seconds": seconds, "segments": segments})
        })
        .collect();
    (rows, session_details)
}

fn query_date(query: &HashMap<String, String>, key: &str) -> Result<Option<NaiveDate>, String> {
    query
        .get(key)
        .filter(|s| !s.is_empty())
        .map(|s| NaiveDate::parse_from_str(s, "%Y-%m-%d").map_err(|_| format!("Invalid {key}")))
        .transpose()
}
fn daily_values<'a>(
    rows: impl Iterator<Item = &'a Row>,
    start: i64,
    end: i64,
    at: i64,
) -> BTreeMap<String, i64> {
    let mut totals = BTreeMap::new();
    for row in rows {
        let mut tick = row.start.max(start);
        let stop = row.end.unwrap_or(at).min(end);
        while tick < stop {
            let stamp = chrono::DateTime::from_timestamp(tick.div_euclid(TICKS_SECOND), 0)
                .unwrap()
                .naive_utc();
            let day = (stamp - Duration::hours(4)).date();
            let next = day_start(day) + TICKS_DAY;
            let finish = next.min(stop);
            *totals.entry(day.to_string()).or_default() += finish - tick;
            tick = finish;
        }
    }
    totals
}
struct Expression {
    terms: Vec<String>,
    code: Option<Vec<super::Op>>,
    empty: bool,
}
impl Expression {
    fn new(text: &str) -> Self {
        let mut terms = Vec::new();
        let code = super::compile(text, &mut terms);
        Self {
            terms,
            code,
            empty: text.trim().is_empty(),
        }
    }
    fn matches(&self, test: impl Fn(&str) -> bool) -> bool {
        if self.empty {
            return true;
        }
        let Some(code) = &self.code else {
            return false;
        };
        let bits = self
            .terms
            .iter()
            .map(|t| (!t.is_empty() && test(t)) as u8)
            .collect::<Vec<_>>();
        super::evaluate(code, &bits, &mut Vec::new())
    }
}
fn parallel_json(value: &Value) -> Value {
    let duration = field(value, "ObservedDuration");
    let seconds = parse_duration(duration);
    json!({"processName":field(value,"ProcessName"),"windowTitle":field(value,"WindowTitle"),"description":field(value,"Description"),"observedSeconds":seconds,"countInTotal":ci_get(value,"CountInTotal").and_then(Value::as_bool).unwrap_or(false)})
}
fn parse_duration(text: &str) -> f64 {
    let parts: Vec<_> = text.split(':').collect();
    if parts.len() != 3 {
        return 0.0;
    }
    let first: Vec<_> = parts[0].split('.').collect();
    let (days, hours) = if first.len() == 2 {
        (
            first[0].parse::<f64>().unwrap_or(0.0),
            first[1].parse::<f64>().unwrap_or(0.0),
        )
    } else {
        (0.0, parts[0].parse::<f64>().unwrap_or(0.0))
    };
    days * 86400.0
        + hours * 3600.0
        + parts[1].parse::<f64>().unwrap_or(0.0) * 60.0
        + parts[2].parse::<f64>().unwrap_or(0.0)
}
