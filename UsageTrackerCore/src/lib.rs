use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

pub mod stats;

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Interval {
    pub start: i64,
    pub end: i64,
}

fn overlap(a: Interval, b: Interval) -> i64 {
    a.end.min(b.end).saturating_sub(a.start.max(b.start)).max(0)
}

#[unsafe(no_mangle)]
pub extern "C" fn shiji_core_version() -> u32 {
    2
}

/// # Safety
/// All buffers must be valid for their declared lengths and not alias mutable outputs.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn shiji_aggregate(
    records: *const Interval,
    count: usize,
    ranges: *const Interval,
    range_count: usize,
    totals: *mut i64,
) -> i32 {
    if records.is_null() || ranges.is_null() || totals.is_null() || range_count > 4096 {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let records = unsafe { slice::from_raw_parts(records, count) };
        let ranges = unsafe { slice::from_raw_parts(ranges, range_count) };
        let totals = unsafe { slice::from_raw_parts_mut(totals, range_count) };
        totals.fill(0);
        for &record in records {
            for (range, total) in ranges.iter().zip(totals.iter_mut()) {
                *total = total.saturating_add(overlap(record, *range));
            }
        }
    }))
    .map_or(-2, |_| 0)
}

/// # Safety
/// Buffers must be valid for their lengths and the output must not alias input records.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn shiji_daily(
    records: *const Interval,
    count: usize,
    first_tick: i64,
    day_ticks: i64,
    days: usize,
    totals: *mut i64,
) -> i32 {
    if records.is_null() || totals.is_null() || day_ticks <= 0 || days > 3_652_500 {
        return -1;
    }
    let Some(end_tick) = (days as i64)
        .checked_mul(day_ticks)
        .and_then(|x| first_tick.checked_add(x))
    else {
        return -1;
    };
    catch_unwind(AssertUnwindSafe(|| {
        let records = unsafe { slice::from_raw_parts(records, count) };
        let totals = unsafe { slice::from_raw_parts_mut(totals, days) };
        totals.fill(0);
        for record in records {
            let start = record.start.max(first_tick);
            let end = record.end.min(end_tick);
            if end <= start {
                continue;
            }
            let first = ((start - first_tick) / day_ticks) as usize;
            let last = ((end - 1 - first_tick) / day_ticks) as usize;
            for (index, total) in totals.iter_mut().enumerate().take(last + 1).skip(first) {
                let day_start = first_tick + (index as i64) * day_ticks;
                *total =
                    total.saturating_add(end.min(day_start + day_ticks) - start.max(day_start));
            }
        }
    }))
    .map_or(-2, |_| 0)
}

#[derive(Clone, Copy)]
enum Op {
    Term(usize),
    Not,
    And,
    Or,
    Difference,
}

struct Parser<'a> {
    chars: Vec<char>,
    pos: usize,
    terms: &'a mut Vec<String>,
    code: Vec<Op>,
    depth: usize,
}

impl Parser<'_> {
    fn current(&self) -> char {
        self.chars.get(self.pos).copied().unwrap_or('\0')
    }
    fn spaces(&mut self) {
        while self.current().is_whitespace() {
            self.pos += 1;
        }
    }
    fn expression(&mut self) -> Result<(), ()> {
        self.difference()?;
        loop {
            self.spaces();
            if !matches!(self.current(), '+' | '＋' | '|') {
                return Ok(());
            }
            self.pos += 1;
            self.difference()?;
            self.code.push(Op::Or);
        }
    }
    fn difference(&mut self) -> Result<(), ()> {
        self.and()?;
        loop {
            self.spaces();
            if !matches!(self.current(), '-' | '－') {
                return Ok(());
            }
            self.pos += 1;
            self.and()?;
            self.code.push(Op::Difference);
        }
    }
    fn and(&mut self) -> Result<(), ()> {
        self.not()?;
        loop {
            self.spaces();
            if !matches!(self.current(), '*' | '＊' | '&') {
                return Ok(());
            }
            self.pos += 1;
            self.not()?;
            self.code.push(Op::And);
        }
    }
    fn not(&mut self) -> Result<(), ()> {
        self.spaces();
        let mut negate = false;
        while matches!(self.current(), '!' | '！') {
            negate = !negate;
            self.pos += 1;
            self.spaces();
        }
        if matches!(self.current(), '(' | '（') {
            self.depth += 1;
            if self.depth > 128 {
                return Err(());
            }
            self.pos += 1;
            self.expression()?;
            self.spaces();
            if matches!(self.current(), ')' | '）') {
                self.pos += 1;
            }
            self.depth -= 1;
        } else {
            let start = self.pos;
            while self.current() != '\0' && !is_operator(self.current()) {
                self.pos += 1;
            }
            let term: String = self.chars[start..self.pos].iter().collect();
            let term = term.trim().to_owned();
            let index = self
                .terms
                .iter()
                .position(|t| t == &term)
                .unwrap_or_else(|| {
                    self.terms.push(term);
                    self.terms.len() - 1
                });
            self.code.push(Op::Term(index));
        }
        if negate {
            self.code.push(Op::Not);
        }
        Ok(())
    }
}

fn is_operator(c: char) -> bool {
    matches!(
        c,
        '+' | '＋' | '*' | '＊' | '-' | '－' | '|' | '&' | '!' | '！' | '(' | ')' | '（' | '）'
    )
}

fn compile(expression: &str, terms: &mut Vec<String>) -> Option<Vec<Op>> {
    if expression.trim().is_empty() {
        return Some(Vec::new());
    }
    let mut parser = Parser {
        chars: expression.chars().collect(),
        pos: 0,
        terms,
        code: Vec::new(),
        depth: 0,
    };
    parser.expression().ok()?;
    parser.spaces();
    (parser.pos == parser.chars.len()).then_some(parser.code)
}

pub(crate) fn evaluate(code: &[Op], matches: &[u8], stack: &mut Vec<bool>) -> bool {
    if code.is_empty() {
        return true;
    }
    stack.clear();
    for op in code {
        match *op {
            Op::Term(index) => stack.push(matches.get(index).copied().unwrap_or(0) != 0),
            Op::Not => {
                let Some(value) = stack.pop() else {
                    return false;
                };
                stack.push(!value);
            }
            _ => {
                let Some(right) = stack.pop() else {
                    return false;
                };
                let Some(left) = stack.pop() else {
                    return false;
                };
                stack.push(match op {
                    Op::And => left && right,
                    Op::Or => left || right,
                    Op::Difference => left && !right,
                    _ => false,
                });
            }
        }
    }
    stack.len() == 1 && stack[0]
}

/// Evaluate postfix expressions against .NET-produced ordinal-ignore-case term matches.
/// No Rust Unicode folding is used, preserving the existing application's text semantics.
/// # Safety
/// Expression is UTF-8; match/output buffers must match the supplied dimensions.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn shiji_filter_matches(
    expression: *const u8,
    expression_len: usize,
    matches: *const u8,
    count: usize,
    term_count: usize,
    output: *mut u8,
) -> i32 {
    if expression.is_null()
        || matches.is_null()
        || output.is_null()
        || count.checked_mul(term_count).is_none()
    {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let text =
            std::str::from_utf8(unsafe { slice::from_raw_parts(expression, expression_len) })
                .map_err(|_| -1)?;
        let mut terms = Vec::new();
        let code = compile(text, &mut terms).ok_or(-3)?;
        if terms.len() != term_count {
            return Err(-3);
        }
        let bits = unsafe { slice::from_raw_parts(matches, count * term_count) };
        let result = unsafe { slice::from_raw_parts_mut(output, count) };
        let mut stack = Vec::with_capacity(code.len());
        for (index, item) in result.iter_mut().enumerate() {
            *item = evaluate(
                &code,
                &bits[index * term_count..(index + 1) * term_count],
                &mut stack,
            ) as u8;
        }
        Ok(())
    }))
    .unwrap_or(Err(-2))
    .map_or_else(|error| error, |_| 0)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn clips_half_open_ranges() {
        assert_eq!(
            overlap(
                Interval { start: 0, end: 100 },
                Interval { start: 40, end: 60 }
            ),
            20
        );
        assert_eq!(
            overlap(
                Interval { start: 0, end: 40 },
                Interval { start: 40, end: 60 }
            ),
            0
        );
        assert_eq!(
            overlap(
                Interval { start: 80, end: 40 },
                Interval { start: 0, end: 100 }
            ),
            0
        );
    }
    #[test]
    fn batches_ranges() {
        let input = [
            Interval { start: 0, end: 100 },
            Interval {
                start: 50,
                end: 120,
            },
        ];
        let ranges = [
            Interval { start: 0, end: 50 },
            Interval {
                start: 50,
                end: 100,
            },
        ];
        let mut totals = [0; 2];
        assert_eq!(
            unsafe { shiji_aggregate(input.as_ptr(), 2, ranges.as_ptr(), 2, totals.as_mut_ptr()) },
            0
        );
        assert_eq!(totals, [50, 100]);
    }
    #[test]
    fn daily_splits_only_intersecting_days() {
        let input = [
            Interval { start: -5, end: 15 },
            Interval { start: 10, end: 30 },
            Interval { start: 30, end: 30 },
        ];
        let mut result = [0; 3];
        assert_eq!(
            unsafe { shiji_daily(input.as_ptr(), input.len(), 0, 10, 3, result.as_mut_ptr()) },
            0
        );
        assert_eq!(result, [10, 15, 10]);
    }

    #[test]
    fn expression_precedence_and_unicode_operators() {
        let mut terms = Vec::new();
        let code = compile("学习＋工作＊!游戏", &mut terms).unwrap();
        assert_eq!(terms, ["学习", "工作", "游戏"]);
        let mut stack = Vec::new();
        assert!(evaluate(&code, &[1, 0, 1], &mut stack));
        assert!(!evaluate(&code, &[0, 1, 1], &mut stack));
        assert!(evaluate(&code, &[0, 1, 0], &mut stack));
    }
    #[test]
    fn difference_is_left_associative() {
        let mut terms = Vec::new();
        let code = compile("a-b-c", &mut terms).unwrap();
        assert!(!evaluate(&code, &[1, 0, 1], &mut Vec::new()));
        assert!(evaluate(&code, &[1, 0, 0], &mut Vec::new()));
    }
    #[test]
    fn handles_empty_malformed_and_deep_input() {
        assert!(compile(" ", &mut Vec::new()).unwrap().is_empty());
        assert!(compile("a)b", &mut Vec::new()).is_none());
        assert!(compile(&"(".repeat(200), &mut Vec::new()).is_none());
        assert_eq!(
            unsafe {
                shiji_aggregate(
                    std::ptr::null(),
                    0,
                    std::ptr::null(),
                    0,
                    std::ptr::null_mut(),
                )
            },
            -1
        );
    }
}
