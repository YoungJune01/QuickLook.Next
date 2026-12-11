use std::collections::BTreeMap;
use std::io::{Read, Seek};

mod compound;

use encoding_rs::{
    Encoding, BIG5, EUC_KR, GBK, SHIFT_JIS, UTF_8, WINDOWS_1250, WINDOWS_1251, WINDOWS_1252,
    WINDOWS_1253, WINDOWS_1254, WINDOWS_1255, WINDOWS_1256, WINDOWS_1257, WINDOWS_1258,
};

use crate::preview::{
    file_name, office_preview_json_with_layout, truncate_preview_text, OfficeCellDto,
    OfficeContext, OfficeLayoutDto, OfficePageDto, OfficeReadError, OfficeResult,
};

use super::{
    format_table_rows, xlsx_builtin_number_format, xlsx_page_size, MAX_OFFICE_ROWS,
    MAX_OFFICE_SHEETS, XLSX_CELL_WIDTH, XLSX_ROW_HEIGHT,
};

const MAX_XLS_WORKBOOK_STREAM_BYTES: usize = 32 * 1024 * 1024;
const MAX_XLS_RECORDS: usize = 250_000;
const MAX_XLS_SHARED_STRINGS: usize = 262_144;
const MAX_XLS_SST_BYTES: usize = 16 * 1024 * 1024;
const MAX_XLS_COLUMNS: usize = 32;
const MAX_XLS_MERGES: usize = 1_024;

const RECORD_EOF: u16 = 0x000A;
const RECORD_CONTINUE: u16 = 0x003C;
const RECORD_CODEPAGE: u16 = 0x0042;
const RECORD_BOUNDSHEET8: u16 = 0x0085;
const RECORD_MULRK: u16 = 0x00BD;
const RECORD_RSTRING: u16 = 0x00D6;
const RECORD_XF: u16 = 0x00E0;
const RECORD_MERGEDCELLS: u16 = 0x00E5;
const RECORD_SST: u16 = 0x00FC;
const RECORD_LABELSST: u16 = 0x00FD;
const RECORD_FORMAT: u16 = 0x041E;
const RECORD_BOF8: u16 = 0x0809;
const RECORD_FORMULA: u16 = 0x0006;
const RECORD_STRING: u16 = 0x0207;
const RECORD_BLANK: u16 = 0x0201;
const RECORD_NUMBER: u16 = 0x0203;
const RECORD_LABEL: u16 = 0x0204;
const RECORD_BOOLERR: u16 = 0x0205;
const RECORD_RK: u16 = 0x027E;
const RECORD_MULBLANK: u16 = 0x00BE;

#[derive(Debug)]
enum BiffError {
    Malformed,
    BudgetExhausted,
    Cancelled,
}

impl From<OfficeReadError> for BiffError {
    fn from(value: OfficeReadError) -> Self {
        match value {
            OfficeReadError::Cancelled => Self::Cancelled,
            OfficeReadError::BudgetExhausted => Self::BudgetExhausted,
        }
    }
}

type BiffResult<T> = Result<T, BiffError>;

#[derive(Clone, Default)]
struct XlsCell {
    text: String,
    xf_index: u16,
    row_span: usize,
    column_span: usize,
}

type XlsCellMap = BTreeMap<(usize, usize), XlsCell>;

struct XlsSheet {
    title: String,
    cells: XlsCellMap,
}

struct XlsWorkbook {
    sheets: Vec<XlsSheet>,
    total_sheet_count: usize,
    content_truncated: bool,
}

#[derive(Default)]
struct XlsFormatting {
    custom_formats: BTreeMap<u16, String>,
    xf_formats: Vec<u16>,
}

enum FormulaString {
    Pending {
        row: usize,
        column: usize,
        xf_index: u16,
    },
}

pub(in crate::preview) fn render_xls<R: Read + Seek>(
    path: &str,
    reader: &mut R,
    source_len: u64,
    context: &mut OfficeContext,
) -> OfficeResult<String> {
    match render_xls_inner(path, reader, source_len, context) {
        Ok(json) => Ok(json),
        Err(BiffError::Malformed) => Ok(String::new()),
        Err(BiffError::BudgetExhausted) => Err(OfficeReadError::BudgetExhausted),
        Err(BiffError::Cancelled) => Err(OfficeReadError::Cancelled),
    }
}

fn render_xls_inner<R: Read + Seek>(
    path: &str,
    reader: &mut R,
    source_len: u64,
    context: &mut OfficeContext,
) -> BiffResult<String> {
    let stream = match read_workbook_stream(reader, source_len, context)? {
        Some(stream) => stream,
        None => return Ok(String::new()),
    };
    context.consume(stream.bytes.len() as u64)?;
    let Some(workbook) = parse_workbook8(&stream.bytes, context, stream.truncated)? else {
        return Ok(String::new());
    };

    let filename = file_name(path);
    let mut sections = Vec::new();
    let mut pages = Vec::new();
    for (sheet_index, sheet) in workbook.sheets.iter().enumerate() {
        let rows = sheet_text_rows(sheet);
        if !rows.is_empty() {
            sections.push(format!(
                "{}\n{}",
                sheet.title,
                format_table_rows(&rows).join("\n")
            ));
        }

        let cells = sheet_layout_cells(sheet);
        if cells.is_empty() && !workbook.content_truncated {
            continue;
        }
        let (width, height) = xlsx_page_size(&cells, &[]);
        pages.push(OfficePageDto {
            title: sheet.title.clone(),
            index: sheet_index + 1,
            width,
            height,
            background_color: None,
            freeze_rows: None,
            freeze_columns: None,
            cells,
            items: Vec::new(),
        });
    }

    let body = if sections.is_empty() && workbook.content_truncated {
        "Status: preview truncated before worksheet cells could be extracted; open the file for all content."
            .to_string()
    } else if sections.is_empty() {
        "Status: no extractable worksheet cells".to_string()
    } else {
        sections.join("\n\n")
    };
    let mut text = format!("Name: {filename}\nKind: Excel workbook\n\n");
    text.push_str(&truncate_preview_text(&body));

    let layout = if pages.is_empty() && workbook.content_truncated {
        Some(OfficeLayoutDto {
            layout_kind: "workbook".to_string(),
            width: 480.0,
            height: 260.0,
            represented_page_count: 1,
            total_page_count: 1,
            page_limit: MAX_OFFICE_SHEETS,
            is_content_truncated: true,
            pages: vec![OfficePageDto {
                title: workbook
                    .sheets
                    .first()
                    .map(|sheet| sheet.title.clone())
                    .unwrap_or_else(|| "Workbook".to_string()),
                index: 1,
                width: 480.0,
                height: 260.0,
                background_color: None,
                freeze_rows: None,
                freeze_columns: None,
                cells: Vec::new(),
                items: Vec::new(),
            }],
        })
    } else if pages.is_empty() {
        None
    } else {
        let width = pages.iter().map(|page| page.width).fold(0.0, f64::max);
        let height = pages.first().map(|page| page.height).unwrap_or(420.0);
        let represented_page_count = pages.len();
        Some(OfficeLayoutDto {
            layout_kind: "workbook".to_string(),
            width,
            height,
            represented_page_count,
            total_page_count: workbook.total_sheet_count.max(represented_page_count),
            page_limit: MAX_OFFICE_SHEETS,
            is_content_truncated: workbook.content_truncated,
            pages,
        })
    };

    Ok(office_preview_json_with_layout(
        path,
        "Excel workbook",
        text,
        "code",
        "text",
        layout,
    ))
}

fn read_workbook_stream<R: Read + Seek>(
    reader: &mut R,
    source_len: u64,
    context: &mut OfficeContext,
) -> BiffResult<Option<compound::CfbRootStream>> {
    compound::read_root_stream(reader, source_len, context, MAX_XLS_WORKBOOK_STREAM_BYTES)
}

fn parse_workbook8(
    stream: &[u8],
    context: &OfficeContext,
    prefix_truncated: bool,
) -> BiffResult<Option<XlsWorkbook>> {
    let mut cursor = RecordCursor::new(stream, context);
    let Some(first) = cursor.next()? else {
        return Ok(None);
    };
    if first.kind != RECORD_BOF8 || first.data.len() < 4 || read_u16(first.data, 0) != Some(0x0600)
    {
        return Ok(None);
    }

    let mut codepage = 1252u16;
    let mut raw_sheets = Vec::<(u32, Vec<u8>)>::new();
    let mut total_sheet_count = 0usize;
    let mut sst_segments = Vec::<&[u8]>::new();
    let mut formatting = XlsFormatting::default();
    let mut content_truncated = prefix_truncated;

    loop {
        let record = match cursor.next() {
            Ok(Some(record)) => record,
            Ok(None) => {
                content_truncated = true;
                break;
            }
            Err(BiffError::Malformed) if prefix_truncated => {
                content_truncated = true;
                break;
            }
            Err(error) => return Err(error),
        };
        match record.kind {
            RECORD_EOF => break,
            RECORD_CODEPAGE => {
                if let Some(value) = read_u16(record.data, 0) {
                    codepage = value;
                }
            }
            RECORD_BOUNDSHEET8 => {
                let Some(offset) = read_u32(record.data, 0) else {
                    return Err(BiffError::Malformed);
                };
                if record.data.len() < 8 {
                    return Err(BiffError::Malformed);
                }
                total_sheet_count = total_sheet_count.saturating_add(1);
                if raw_sheets.len() < MAX_OFFICE_SHEETS {
                    raw_sheets.push((offset, record.data[6..].to_vec()));
                }
            }
            RECORD_SST => {
                sst_segments.push(record.data);
                while cursor.peek_kind() == Some(RECORD_CONTINUE) {
                    let continuation = match cursor.next() {
                        Ok(Some(continuation)) => continuation,
                        Ok(None) => {
                            content_truncated = true;
                            break;
                        }
                        Err(BiffError::Malformed) if prefix_truncated => {
                            content_truncated = true;
                            break;
                        }
                        Err(error) => return Err(error),
                    };
                    sst_segments.push(continuation.data);
                }
            }
            RECORD_FORMAT => {
                if record.data.len() >= 3 {
                    if let Some(ifmt) = read_u16(record.data, 0) {
                        if let Some(value) = decode_xl_unicode_string(
                            &record.data[2..],
                            encoding_for_codepage(codepage),
                        ) {
                            if !value.is_empty() {
                                formatting.custom_formats.insert(ifmt, value);
                            }
                        }
                    }
                }
            }
            RECORD_XF => {
                if let Some(ifmt) = read_u16(record.data, 2) {
                    formatting.xf_formats.push(ifmt);
                }
            }
            _ => {}
        }
    }

    let encoding = encoding_for_codepage(codepage);
    let (shared_strings, sst_truncated) = if sst_segments.is_empty() {
        (Vec::new(), false)
    } else {
        parse_sst(&sst_segments, encoding)?
    };
    content_truncated |= sst_truncated;

    let mut sheets = Vec::new();
    for (sheet_index, (offset, raw_name)) in raw_sheets.iter().enumerate() {
        let title = decode_short_xl_unicode_string(raw_name, encoding)
            .filter(|name| !name.is_empty())
            .unwrap_or_else(|| format!("Sheet {}", sheet_index + 1));
        let (cells, sheet_truncated) = parse_worksheet8(
            stream,
            *offset as usize,
            &shared_strings,
            &formatting,
            encoding,
            context,
            prefix_truncated,
        )?;
        content_truncated |= sheet_truncated;
        sheets.push(XlsSheet { title, cells });
    }

    Ok(Some(XlsWorkbook {
        sheets,
        total_sheet_count: total_sheet_count.max(1),
        content_truncated,
    }))
}

fn parse_worksheet8(
    stream: &[u8],
    offset: usize,
    shared_strings: &[String],
    formatting: &XlsFormatting,
    encoding: &'static Encoding,
    context: &OfficeContext,
    allow_truncated: bool,
) -> BiffResult<(XlsCellMap, bool)> {
    if offset >= stream.len() {
        return Ok((BTreeMap::new(), true));
    }
    let mut cursor = RecordCursor::new(&stream[offset..], context);
    let first = match cursor.next() {
        Ok(first) => first,
        Err(BiffError::Malformed) if allow_truncated => return Ok((BTreeMap::new(), true)),
        Err(error) => return Err(error),
    };
    let Some(first) = first else {
        return Ok((BTreeMap::new(), true));
    };
    if first.kind != RECORD_BOF8 || first.data.len() < 2 || read_u16(first.data, 0) != Some(0x0600)
    {
        return Ok((BTreeMap::new(), false));
    }

    let mut cells = BTreeMap::new();
    let mut merges = Vec::<(usize, usize, usize, usize)>::new();
    let mut pending_formula = None::<FormulaString>;
    let mut reached_eof = false;

    loop {
        let record = match cursor.next() {
            Ok(Some(record)) => record,
            Ok(None) => break,
            Err(BiffError::Malformed) if allow_truncated => break,
            Err(error) => return Err(error),
        };
        if record.kind != RECORD_STRING {
            pending_formula = None;
        }
        match record.kind {
            RECORD_EOF => {
                reached_eof = true;
                break;
            }
            RECORD_NUMBER => {
                if let (Some(row), Some(column), Some(value), Some(xf_index)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_f64(record.data, 6),
                    read_u16(record.data, 4),
                ) {
                    retain_cell(
                        &mut cells,
                        row as usize,
                        column as usize,
                        format_cell_number(value, xf_index, formatting),
                        xf_index,
                    );
                }
            }
            RECORD_RK => {
                if let (Some(row), Some(column), Some(xf_index), Some(rk)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_u16(record.data, 4),
                    read_u32(record.data, 6),
                ) {
                    retain_cell(
                        &mut cells,
                        row as usize,
                        column as usize,
                        format_cell_number(decode_rk(rk), xf_index, formatting),
                        xf_index,
                    );
                }
            }
            RECORD_MULRK => {
                if record.data.len() >= 6 {
                    let row = read_u16(record.data, 0).unwrap_or(0) as usize;
                    let first_column = read_u16(record.data, 2).unwrap_or(0) as usize;
                    let last_column =
                        read_u16(record.data, record.data.len() - 2).unwrap_or(0) as usize;
                    let entries = &record.data[4..record.data.len() - 2];
                    if entries.len() % 6 == 0 && first_column <= last_column {
                        for (index, entry) in entries.chunks_exact(6).enumerate() {
                            let xf_index = read_u16(entry, 0).unwrap_or(0);
                            let rk = read_u32(entry, 2).unwrap_or(0);
                            retain_cell(
                                &mut cells,
                                row,
                                first_column.saturating_add(index),
                                format_cell_number(decode_rk(rk), xf_index, formatting),
                                xf_index,
                            );
                        }
                    }
                }
            }
            RECORD_LABELSST => {
                if let (Some(row), Some(column), Some(xf_index), Some(index)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_u16(record.data, 4),
                    read_u32(record.data, 6),
                ) {
                    let text = shared_strings
                        .get(index as usize)
                        .cloned()
                        .unwrap_or_default();
                    retain_cell(&mut cells, row as usize, column as usize, text, xf_index);
                }
            }
            RECORD_LABEL | RECORD_RSTRING => {
                if let (Some(row), Some(column), Some(xf_index)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_u16(record.data, 4),
                ) {
                    let text = record
                        .data
                        .get(6..)
                        .and_then(|value| decode_xl_unicode_string(value, encoding))
                        .unwrap_or_default();
                    retain_cell(&mut cells, row as usize, column as usize, text, xf_index);
                }
            }
            RECORD_BOOLERR => {
                if let (Some(row), Some(column), Some(xf_index), Some(value), Some(kind)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_u16(record.data, 4),
                    record.data.get(6).copied(),
                    record.data.get(7).copied(),
                ) {
                    let text = if kind == 0 {
                        if value == 0 { "FALSE" } else { "TRUE" }.to_string()
                    } else {
                        excel_error_text(value).to_string()
                    };
                    retain_cell(&mut cells, row as usize, column as usize, text, xf_index);
                }
            }
            RECORD_FORMULA => {
                if let (Some(row), Some(column), Some(xf_index), Some(value)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_u16(record.data, 4),
                    record.data.get(6..14),
                ) {
                    let row = row as usize;
                    let column = column as usize;
                    match formula_cached_text(value, xf_index, formatting) {
                        Some(text) => retain_cell(&mut cells, row, column, text, xf_index),
                        None => {
                            pending_formula = Some(FormulaString::Pending {
                                row,
                                column,
                                xf_index,
                            })
                        }
                    }
                }
            }
            RECORD_STRING => {
                if let Some(FormulaString::Pending {
                    row,
                    column,
                    xf_index,
                }) = pending_formula.take()
                {
                    let text = decode_xl_unicode_string(record.data, encoding).unwrap_or_default();
                    retain_cell(&mut cells, row, column, text, xf_index);
                }
            }
            RECORD_BLANK => {
                if let (Some(row), Some(column), Some(xf_index)) = (
                    read_u16(record.data, 0),
                    read_u16(record.data, 2),
                    read_u16(record.data, 4),
                ) {
                    retain_cell(
                        &mut cells,
                        row as usize,
                        column as usize,
                        String::new(),
                        xf_index,
                    );
                }
            }
            RECORD_MULBLANK => {
                if record.data.len() >= 6 {
                    let row = read_u16(record.data, 0).unwrap_or(0) as usize;
                    let first_column = read_u16(record.data, 2).unwrap_or(0) as usize;
                    let entries = &record.data[4..record.data.len() - 2];
                    if entries.len() % 2 == 0 {
                        for (index, entry) in entries.chunks_exact(2).enumerate() {
                            let xf_index = read_u16(entry, 0).unwrap_or(0);
                            retain_cell(
                                &mut cells,
                                row,
                                first_column.saturating_add(index),
                                String::new(),
                                xf_index,
                            );
                        }
                    }
                }
            }
            RECORD_MERGEDCELLS => {
                parse_merged_cells(record.data, &mut merges);
            }
            _ => {}
        }
    }

    fill_grid_cells(&mut cells);
    apply_merged_cells(&mut cells, &merges);
    Ok((cells, !reached_eof))
}

fn retain_cell(
    cells: &mut BTreeMap<(usize, usize), XlsCell>,
    row: usize,
    column: usize,
    text: String,
    xf_index: u16,
) {
    if row >= MAX_OFFICE_ROWS || column >= MAX_XLS_COLUMNS {
        return;
    }
    let cell = cells.entry((row, column)).or_default();
    cell.text = text;
    cell.xf_index = xf_index;
}

fn parse_merged_cells(data: &[u8], merges: &mut Vec<(usize, usize, usize, usize)>) {
    let Some(count) = read_u16(data, 0) else {
        return;
    };
    for index in 0..usize::from(count).min(MAX_XLS_MERGES) {
        let offset = 2 + index * 8;
        let Some(first_row) = read_u16(data, offset) else {
            break;
        };
        let Some(last_row) = read_u16(data, offset + 2) else {
            break;
        };
        let Some(first_column) = read_u16(data, offset + 4) else {
            break;
        };
        let Some(last_column) = read_u16(data, offset + 6) else {
            break;
        };
        if first_row <= last_row && first_column <= last_column {
            merges.push((
                first_row as usize,
                first_column as usize,
                (last_row - first_row) as usize + 1,
                (last_column - first_column) as usize + 1,
            ));
        }
    }
}

fn apply_merged_cells(
    cells: &mut BTreeMap<(usize, usize), XlsCell>,
    merges: &[(usize, usize, usize, usize)],
) {
    for &(row, column, row_span, column_span) in merges {
        if row >= MAX_OFFICE_ROWS || column >= MAX_XLS_COLUMNS {
            continue;
        }
        let clipped_rows = row_span.min(MAX_OFFICE_ROWS - row).max(1);
        let clipped_columns = column_span.min(MAX_XLS_COLUMNS - column).max(1);
        let cell = cells.entry((row, column)).or_default();
        cell.row_span = cell.row_span.max(clipped_rows);
        cell.column_span = cell.column_span.max(clipped_columns);
        for target_row in row..row + clipped_rows {
            for target_column in column..column + clipped_columns {
                if (target_row, target_column) != (row, column) {
                    cells.remove(&(target_row, target_column));
                }
            }
        }
    }
}

fn fill_grid_cells(cells: &mut BTreeMap<(usize, usize), XlsCell>) {
    let Some(max_row) = cells.keys().map(|(row, _)| *row).max() else {
        return;
    };
    let Some(max_column) = cells.keys().map(|(_, column)| *column).max() else {
        return;
    };
    for row in 0..=max_row.min(MAX_OFFICE_ROWS - 1) {
        for column in 0..=max_column.min(MAX_XLS_COLUMNS - 1) {
            cells.entry((row, column)).or_default();
        }
    }
}

fn sheet_text_rows(sheet: &XlsSheet) -> Vec<Vec<String>> {
    let mut rows = BTreeMap::<usize, Vec<String>>::new();
    for (&(row, column), cell) in &sheet.cells {
        if row >= MAX_OFFICE_ROWS || column >= MAX_XLS_COLUMNS || cell.text.trim().is_empty() {
            continue;
        }
        let values = rows.entry(row).or_default();
        if values.len() <= column {
            values.resize(column + 1, String::new());
        }
        values[column] = cell.text.clone();
    }
    rows.into_values()
        .map(|mut row| {
            while row.last().is_some_and(|value| value.trim().is_empty()) {
                row.pop();
            }
            row
        })
        .filter(|row| !row.is_empty())
        .take(MAX_OFFICE_ROWS)
        .collect()
}

fn sheet_layout_cells(sheet: &XlsSheet) -> Vec<OfficeCellDto> {
    sheet
        .cells
        .iter()
        .filter_map(|(&(row, column), cell)| {
            if row >= MAX_OFFICE_ROWS || column >= MAX_XLS_COLUMNS {
                return None;
            }
            Some(OfficeCellDto {
                row,
                column,
                text: cell.text.clone(),
                x: column as f64 * XLSX_CELL_WIDTH,
                y: row as f64 * XLSX_ROW_HEIGHT,
                width: cell.column_span.max(1) as f64 * XLSX_CELL_WIDTH,
                height: cell.row_span.max(1) as f64 * XLSX_ROW_HEIGHT,
                row_span: cell.row_span.max(1),
                column_span: cell.column_span.max(1),
                number_format: None,
                fill_color: None,
                text_color: None,
                horizontal_alignment: None,
                vertical_alignment: None,
                bold: false,
                italic: false,
                font_size: None,
                wrap_text: false,
            })
        })
        .collect()
}

fn parse_sst(segments: &[&[u8]], encoding: &'static Encoding) -> BiffResult<(Vec<String>, bool)> {
    let Some(first) = segments.first() else {
        return Ok((Vec::new(), false));
    };
    if first.len() < 8 {
        return Ok((Vec::new(), true));
    }
    let Some(unique_count) = read_u16(first, 4).map(usize::from) else {
        return Ok((Vec::new(), true));
    };
    let total_bytes = segments
        .iter()
        .try_fold(0usize, |total, segment| total.checked_add(segment.len()))
        .ok_or(BiffError::BudgetExhausted)?;
    let mut truncated = unique_count > MAX_XLS_SHARED_STRINGS || total_bytes > MAX_XLS_SST_BYTES;
    let string_limit = unique_count.min(MAX_XLS_SHARED_STRINGS);

    let mut cursor = ChunkCursor::new(segments, 8);
    let mut strings = Vec::with_capacity(string_limit);
    for _ in 0..string_limit {
        let parsed = (|| -> BiffResult<String> {
            let character_count = cursor.read_u16()? as usize;
            let flags = cursor.read_u8()?;
            let high_byte = flags & 0x01 != 0;
            let rich_runs = if flags & 0x08 != 0 {
                cursor.read_u16()? as usize
            } else {
                0
            };
            let extension_bytes = if flags & 0x04 != 0 {
                usize::try_from(cursor.read_u32()?).map_err(|_| BiffError::Malformed)?
            } else {
                0
            };
            if rich_runs > 65_535 || extension_bytes > MAX_XLS_SST_BYTES {
                return Err(BiffError::Malformed);
            }
            let text = cursor.read_characters(character_count, high_byte, encoding)?;
            cursor.skip(rich_runs.saturating_mul(4))?;
            cursor.skip(extension_bytes)?;
            Ok(text)
        })();
        match parsed {
            Ok(text) => strings.push(text),
            Err(BiffError::Malformed) => {
                truncated = true;
                break;
            }
            Err(error) => return Err(error),
        }
    }
    if strings.len() < unique_count {
        truncated = true;
    }
    Ok((strings, truncated))
}

struct ChunkCursor<'a> {
    chunks: &'a [&'a [u8]],
    chunk_index: usize,
    offset: usize,
}

impl<'a> ChunkCursor<'a> {
    fn new(chunks: &'a [&'a [u8]], offset: usize) -> Self {
        Self {
            chunks,
            chunk_index: 0,
            offset,
        }
    }

    fn read_u8(&mut self) -> BiffResult<u8> {
        let mut bytes = [0u8; 1];
        self.read_exact(&mut bytes)?;
        Ok(bytes[0])
    }

    fn read_u16(&mut self) -> BiffResult<u16> {
        let mut bytes = [0u8; 2];
        self.read_exact(&mut bytes)?;
        Ok(u16::from_le_bytes(bytes))
    }

    fn read_u32(&mut self) -> BiffResult<u32> {
        let mut bytes = [0u8; 4];
        self.read_exact(&mut bytes)?;
        Ok(u32::from_le_bytes(bytes))
    }

    fn read_exact(&mut self, output: &mut [u8]) -> BiffResult<()> {
        let mut written = 0usize;
        while written < output.len() {
            let Some(chunk) = self.chunks.get(self.chunk_index) else {
                return Err(BiffError::Malformed);
            };
            if self.offset >= chunk.len() {
                self.chunk_index += 1;
                self.offset = 0;
                continue;
            }
            let count = (output.len() - written).min(chunk.len() - self.offset);
            output[written..written + count]
                .copy_from_slice(&chunk[self.offset..self.offset + count]);
            self.offset += count;
            written += count;
        }
        Ok(())
    }

    fn read_characters(
        &mut self,
        mut remaining: usize,
        mut high_byte: bool,
        encoding: &'static Encoding,
    ) -> BiffResult<String> {
        let mut value = String::new();
        while remaining > 0 {
            let Some(chunk) = self.chunks.get(self.chunk_index) else {
                return Err(BiffError::Malformed);
            };
            if self.offset >= chunk.len() {
                self.chunk_index += 1;
                self.offset = 0;
                continue;
            }
            let width = if high_byte { 2 } else { 1 };
            let available = chunk.len() - self.offset;
            if available < width {
                return Err(BiffError::Malformed);
            }
            let available_characters = available / width;
            let take_characters = remaining.min(available_characters);
            let take_bytes = take_characters * width;
            value.push_str(&decode_character_chunk(
                &chunk[self.offset..self.offset + take_bytes],
                high_byte,
                encoding,
            ));
            self.offset += take_bytes;
            remaining -= take_characters;
            if remaining > 0 {
                self.chunk_index += 1;
                self.offset = 0;
                let flags = self.read_u8()?;
                high_byte = flags & 0x01 != 0;
            }
        }
        Ok(value)
    }

    fn skip(&mut self, mut count: usize) -> BiffResult<()> {
        while count > 0 {
            let Some(chunk) = self.chunks.get(self.chunk_index) else {
                return Err(BiffError::Malformed);
            };
            if self.offset >= chunk.len() {
                self.chunk_index += 1;
                self.offset = 0;
                continue;
            }
            let consumed = count.min(chunk.len() - self.offset);
            self.offset += consumed;
            count -= consumed;
        }
        Ok(())
    }
}

fn decode_character_chunk(bytes: &[u8], high_byte: bool, encoding: &'static Encoding) -> String {
    if high_byte {
        let units = bytes
            .chunks_exact(2)
            .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
            .collect::<Vec<_>>();
        String::from_utf16_lossy(&units)
    } else {
        let (value, _, _) = encoding.decode(bytes);
        value.into_owned()
    }
}

fn decode_xl_unicode_string(data: &[u8], encoding: &'static Encoding) -> Option<String> {
    let character_count = read_u16(data, 0)? as usize;
    let flags = *data.get(2)?;
    let high_byte = flags & 0x01 != 0;
    let width = if high_byte { 2 } else { 1 };
    let end = 3usize.checked_add(character_count.checked_mul(width)?)?;
    Some(decode_character_chunk(
        data.get(3..end)?,
        high_byte,
        encoding,
    ))
}

fn decode_short_xl_unicode_string(data: &[u8], encoding: &'static Encoding) -> Option<String> {
    let character_count = *data.first()? as usize;
    let flags = *data.get(1)?;
    let high_byte = flags & 0x01 != 0;
    let width = if high_byte { 2 } else { 1 };
    let end = 2usize.checked_add(character_count.checked_mul(width)?)?;
    Some(decode_character_chunk(
        data.get(2..end)?,
        high_byte,
        encoding,
    ))
}

fn encoding_for_codepage(codepage: u16) -> &'static Encoding {
    match codepage {
        932 => SHIFT_JIS,
        936 => GBK,
        949 => EUC_KR,
        950 => BIG5,
        1250 => WINDOWS_1250,
        1251 => WINDOWS_1251,
        1252 => WINDOWS_1252,
        1253 => WINDOWS_1253,
        1254 => WINDOWS_1254,
        1255 => WINDOWS_1255,
        1256 => WINDOWS_1256,
        1257 => WINDOWS_1257,
        1258 => WINDOWS_1258,
        65001 => UTF_8,
        _ => WINDOWS_1252,
    }
}

fn format_cell_number(value: f64, xf_index: u16, formatting: &XlsFormatting) -> String {
    let format_id = formatting
        .xf_formats
        .get(xf_index as usize)
        .copied()
        .unwrap_or(0);
    let format = formatting
        .custom_formats
        .get(&format_id)
        .cloned()
        .or_else(|| xlsx_builtin_number_format(u32::from(format_id)).map(str::to_string));
    format_excel_number(value, format.as_deref())
}

fn format_excel_number(value: f64, format: Option<&str>) -> String {
    if !value.is_finite() {
        return String::new();
    }
    let Some(format) = format else {
        return value.to_string();
    };
    if format.contains('%') {
        let decimals = format
            .split('.')
            .nth(1)
            .map(|tail| tail.chars().take_while(|ch| *ch == '0').count())
            .unwrap_or(0)
            .min(6);
        return format!("{:.*}%", decimals, value * 100.0);
    }
    if format_is_date_like(format) {
        return format_excel_date(value, format);
    }
    value.to_string()
}

fn format_is_date_like(format: &str) -> bool {
    let lower = format.to_ascii_lowercase();
    (lower.contains('y') || lower.contains('d'))
        && !lower.contains('#')
        && !lower.contains('0')
        && !lower.contains('%')
}

fn format_excel_date(value: f64, format: &str) -> String {
    let days = value.floor() as i64;
    let total_seconds = ((value - value.floor()) * 86_400.0)
        .round()
        .clamp(0.0, 86_399.0) as u64;
    let mut day_offset = days - 25_569;
    if days == 60 {
        day_offset += 1;
    }
    let (year, month, day) = civil_date_from_days(day_offset);
    let hours = total_seconds / 3_600;
    let minutes = (total_seconds % 3_600) / 60;
    let seconds = total_seconds % 60;
    let lower = format.to_ascii_lowercase();
    let has_time = lower.contains('h') || lower.contains('s');
    if has_time && lower.contains('y') {
        format!("{year:04}-{month:02}-{day:02} {hours:02}:{minutes:02}:{seconds:02}")
    } else if has_time {
        format!("{hours:02}:{minutes:02}:{seconds:02}")
    } else {
        format!("{year:04}-{month:02}-{day:02}")
    }
}

fn civil_date_from_days(days_since_unix_epoch: i64) -> (i64, i64, i64) {
    let z = days_since_unix_epoch + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let day_of_era = z - era * 146_097;
    let year_of_era =
        (day_of_era - day_of_era / 1_460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let mut year = year_of_era + era * 400;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let month_prime = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * month_prime + 2) / 5 + 1;
    let month = month_prime + if month_prime < 10 { 3 } else { -9 };
    year += i64::from(month <= 2);
    (year, month, day)
}

fn decode_rk(bits: u32) -> f64 {
    let divide_by_100 = bits & 0x01 != 0;
    let is_integer = bits & 0x02 != 0;
    let value = if is_integer {
        f64::from((bits as i32) >> 2)
    } else {
        f64::from_bits(u64::from(bits & 0xFFFF_FFFC) << 32)
    };
    if divide_by_100 {
        value / 100.0
    } else {
        value
    }
}

fn formula_cached_text(value: &[u8], xf_index: u16, formatting: &XlsFormatting) -> Option<String> {
    if value.len() < 8 {
        return None;
    }
    if value[6] == 0xFF && value[7] == 0xFF {
        return Some(match value[0] {
            0x00 => return None,
            0x01 => if value.get(2).copied().unwrap_or(0) == 0 {
                "FALSE"
            } else {
                "TRUE"
            }
            .to_string(),
            0x02 => excel_error_text(value.get(2).copied().unwrap_or(0)).to_string(),
            0x03 => String::new(),
            _ => String::new(),
        });
    }
    Some(format_cell_number(
        f64::from_le_bytes(value[..8].try_into().ok()?),
        xf_index,
        formatting,
    ))
}

fn excel_error_text(error: u8) -> &'static str {
    match error {
        0x00 => "#NULL!",
        0x07 => "#DIV/0!",
        0x0F => "#VALUE!",
        0x17 => "#REF!",
        0x1D => "#NAME?",
        0x24 => "#NUM!",
        0x2A => "#N/A",
        0x2B => "#GETTING_DATA",
        _ => "#ERROR!",
    }
}

struct RecordCursor<'a, 'b> {
    bytes: &'a [u8],
    offset: usize,
    record_count: usize,
    context: &'b OfficeContext,
}

#[derive(Clone, Copy)]
struct Record<'a> {
    kind: u16,
    data: &'a [u8],
}

impl<'a, 'b> RecordCursor<'a, 'b> {
    fn new(bytes: &'a [u8], context: &'b OfficeContext) -> Self {
        Self {
            bytes,
            offset: 0,
            record_count: 0,
            context,
        }
    }

    fn next(&mut self) -> BiffResult<Option<Record<'a>>> {
        if self.offset.saturating_add(4) > self.bytes.len() {
            return Ok(None);
        }
        let kind = u16::from_le_bytes([self.bytes[self.offset], self.bytes[self.offset + 1]]);
        let length =
            u16::from_le_bytes([self.bytes[self.offset + 2], self.bytes[self.offset + 3]]) as usize;
        let start = self.offset + 4;
        let Some(end) = start.checked_add(length) else {
            return Err(BiffError::Malformed);
        };
        let Some(data) = self.bytes.get(start..end) else {
            return Err(BiffError::Malformed);
        };
        self.offset = end;
        self.record_count += 1;
        if self.record_count > MAX_XLS_RECORDS {
            return Err(BiffError::BudgetExhausted);
        }
        if self.record_count.is_multiple_of(256) {
            self.context.check_cancelled()?;
        }
        Ok(Some(Record { kind, data }))
    }

    fn peek_kind(&self) -> Option<u16> {
        if self.offset.saturating_add(2) > self.bytes.len() {
            return None;
        }
        Some(u16::from_le_bytes([
            self.bytes[self.offset],
            self.bytes[self.offset + 1],
        ]))
    }
}

fn read_u16(data: &[u8], offset: usize) -> Option<u16> {
    Some(u16::from_le_bytes(
        data.get(offset..offset + 2)?.try_into().ok()?,
    ))
}

fn read_u32(data: &[u8], offset: usize) -> Option<u32> {
    Some(u32::from_le_bytes(
        data.get(offset..offset + 4)?.try_into().ok()?,
    ))
}

fn read_f64(data: &[u8], offset: usize) -> Option<f64> {
    Some(f64::from_le_bytes(
        data.get(offset..offset + 8)?.try_into().ok()?,
    ))
}

#[cfg(test)]
mod tests {
    use std::fs::File;
    use std::io::Cursor;
    use std::io::Write;

    use super::*;

    fn record(kind: u16, data: &[u8]) -> Vec<u8> {
        let mut bytes = Vec::with_capacity(4 + data.len());
        bytes.extend_from_slice(&kind.to_le_bytes());
        bytes.extend_from_slice(&(data.len() as u16).to_le_bytes());
        bytes.extend_from_slice(data);
        bytes
    }

    fn bof_record() -> Vec<u8> {
        let mut data = vec![0u8; 16];
        data[..2].copy_from_slice(&0x0600u16.to_le_bytes());
        data[2..4].copy_from_slice(&0x0005u16.to_le_bytes());
        record(RECORD_BOF8, &data)
    }

    fn eof_record() -> Vec<u8> {
        record(RECORD_EOF, &[])
    }

    fn unicode_string(value: &str) -> Vec<u8> {
        let units = value.encode_utf16().collect::<Vec<_>>();
        let mut bytes = Vec::with_capacity(3 + units.len() * 2);
        bytes.extend_from_slice(&(units.len() as u16).to_le_bytes());
        bytes.push(0x01);
        for unit in units {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        bytes
    }

    fn short_unicode_string(value: &str) -> Vec<u8> {
        let units = value.encode_utf16().collect::<Vec<_>>();
        let mut bytes = Vec::with_capacity(2 + units.len() * 2);
        bytes.push(units.len() as u8);
        bytes.push(0x01);
        for unit in units {
            bytes.extend_from_slice(&unit.to_le_bytes());
        }
        bytes
    }

    fn synthetic_workbook() -> Vec<u8> {
        let sheet_name = short_unicode_string("数据");
        let mut bound_sheet_data = vec![0u8; 6];
        bound_sheet_data.extend_from_slice(&sheet_name);

        let mut sst_data = Vec::new();
        sst_data.extend_from_slice(&1u32.to_le_bytes());
        sst_data.extend_from_slice(&1u32.to_le_bytes());
        sst_data.extend_from_slice(&unicode_string("你好"));

        let mut globals = bof_record();
        let bound_sheet = record(RECORD_BOUNDSHEET8, &bound_sheet_data);
        let bound_sheet_offset_position = globals.len() + 4;
        globals.extend_from_slice(&bound_sheet);
        globals.extend_from_slice(&record(RECORD_SST, &sst_data));
        globals.extend_from_slice(&eof_record());

        let worksheet_offset = globals.len() as u32;
        globals[bound_sheet_offset_position..bound_sheet_offset_position + 4]
            .copy_from_slice(&worksheet_offset.to_le_bytes());

        let mut label_data = Vec::new();
        label_data.extend_from_slice(&0u16.to_le_bytes());
        label_data.extend_from_slice(&0u16.to_le_bytes());
        label_data.extend_from_slice(&0u16.to_le_bytes());
        label_data.extend_from_slice(&0u32.to_le_bytes());

        let mut number_data = Vec::new();
        number_data.extend_from_slice(&1u16.to_le_bytes());
        number_data.extend_from_slice(&1u16.to_le_bytes());
        number_data.extend_from_slice(&0u16.to_le_bytes());
        number_data.extend_from_slice(&12.5f64.to_le_bytes());

        let mut merge_data = Vec::new();
        merge_data.extend_from_slice(&1u16.to_le_bytes());
        merge_data.extend_from_slice(&2u16.to_le_bytes());
        merge_data.extend_from_slice(&3u16.to_le_bytes());
        merge_data.extend_from_slice(&0u16.to_le_bytes());
        merge_data.extend_from_slice(&1u16.to_le_bytes());

        let mut worksheet = bof_record();
        worksheet.extend_from_slice(&record(RECORD_LABELSST, &label_data));
        worksheet.extend_from_slice(&record(RECORD_NUMBER, &number_data));
        worksheet.extend_from_slice(&record(RECORD_MERGEDCELLS, &merge_data));
        worksheet.extend_from_slice(&eof_record());
        globals.extend_from_slice(&worksheet);
        globals
    }

    #[test]
    fn biff8_workbook_parses_unicode_sst_numbers_and_merges() {
        let stream = synthetic_workbook();
        let context = OfficeContext::new(None);
        let workbook = parse_workbook8(&stream, &context, false)
            .expect("parse workbook")
            .expect("BIFF8 workbook");

        assert_eq!(workbook.total_sheet_count, 1);
        assert_eq!(workbook.sheets.len(), 1);
        assert_eq!(workbook.sheets[0].title, "数据");
        assert_eq!(workbook.sheets[0].cells[&(0, 0)].text, "你好");
        assert_eq!(workbook.sheets[0].cells[&(1, 1)].text, "12.5");
        assert_eq!(workbook.sheets[0].cells[&(2, 0)].row_span, 2);
        assert_eq!(workbook.sheets[0].cells[&(2, 0)].column_span, 2);
        assert!(!workbook.sheets[0].cells.contains_key(&(3, 1)));
    }

    #[test]
    fn biff8_workbook_stream_is_read_from_the_workbook_cfb_stream() {
        let workbook_bytes = synthetic_workbook();
        let mut compound = cfb::OpenOptions::new()
            .create_with(Cursor::new(Vec::<u8>::new()))
            .expect("create CFB");
        {
            let mut stream = compound.create_stream("Workbook").expect("Workbook stream");
            stream.write_all(&workbook_bytes).expect("write BIFF data");
        }
        compound.flush().expect("flush CFB");
        let mut cursor = compound.into_inner();
        let source_len = cursor.get_ref().len() as u64;
        cursor
            .seek(std::io::SeekFrom::Start(0))
            .expect("rewind CFB");
        let mut context = OfficeContext::new(None);

        let extracted = read_workbook_stream(&mut cursor, source_len, &mut context)
            .expect("read workbook stream")
            .expect("workbook stream");

        assert!(!extracted.truncated);
        assert_eq!(extracted.bytes, workbook_bytes);
    }

    #[test]
    fn biff8_layout_keeps_the_first_48_by_32_window() {
        let mut cells = BTreeMap::<(usize, usize), XlsCell>::new();
        retain_cell(&mut cells, 47, 31, "visible".into(), 0);
        retain_cell(&mut cells, 48, 0, "row-limit".into(), 0);
        retain_cell(&mut cells, 0, 32, "column-limit".into(), 0);

        assert_eq!(cells.len(), 1);
        assert_eq!(cells[&(47, 31)].text, "visible");
    }
    #[test]
    fn external_xls_fixture_smoke_when_configured() {
        let Ok(path) = std::env::var("QUICKLOOK_XLS_FIXTURE") else {
            return;
        };
        let mut file = File::open(&path).expect("external XLS fixture");
        let source_len = file.metadata().expect("fixture metadata").len();
        let mut context = OfficeContext::new(None);
        file.seek(std::io::SeekFrom::Start(0)).expect("rewind XLS");
        let stream = read_workbook_stream(&mut file, source_len, &mut context)
            .expect("read external workbook stream")
            .expect("external workbook stream");
        let parsed = parse_workbook8(&stream.bytes, &context, stream.truncated)
            .expect("parse external BIFF8");
        assert!(parsed.is_some(), "external BIFF8 workbook did not parse");
        file.seek(std::io::SeekFrom::Start(0)).expect("rewind XLS");
        let json =
            render_xls_inner(&path, &mut file, source_len, &mut context).expect("render XLS");
        let value: serde_json::Value = serde_json::from_str(&json).expect("preview JSON");
        assert_eq!(value["kind"], "office");
        assert!(value["text"]
            .as_str()
            .is_some_and(|text| text.contains("Excel workbook")));
        assert!(json.contains("无线三级流量来源详情"));
        assert!(json.contains("来源名称"));
        assert!(json.contains("访客数"));
        let layout = &value["officeLayout"];
        assert_eq!(layout["layoutKind"], "workbook");
        assert!(layout["pages"][0]["cells"]
            .as_array()
            .is_some_and(|cells| cells.len() > 16));
    }
    #[test]
    fn biff8_worksheet_prefix_keeps_rows_before_a_truncated_eof() {
        let mut label_data = Vec::new();
        label_data.extend_from_slice(&0u16.to_le_bytes());
        label_data.extend_from_slice(&0u16.to_le_bytes());
        label_data.extend_from_slice(&0u16.to_le_bytes());
        label_data.extend_from_slice(&0u32.to_le_bytes());
        let mut worksheet = bof_record();
        worksheet.extend_from_slice(&record(RECORD_LABELSST, &label_data));
        let context = OfficeContext::new(None);
        let shared = vec!["Partial row".to_string()];

        let (cells, truncated) = parse_worksheet8(
            &worksheet,
            0,
            &shared,
            &XlsFormatting::default(),
            WINDOWS_1252,
            &context,
            false,
        )
        .expect("parse worksheet prefix");

        assert!(truncated);
        assert_eq!(cells[&(0, 0)].text, "Partial row");
    }

    #[test]
    fn biff8_workbook_stream_prefix_never_reports_a_budget_error() {
        let mut workbook_bytes = synthetic_workbook();
        workbook_bytes.extend_from_slice(&vec![0u8; 16 * 1024]);
        let mut compound = cfb::OpenOptions::new()
            .create_with(Cursor::new(Vec::<u8>::new()))
            .expect("create CFB");
        {
            let mut stream = compound.create_stream("Workbook").expect("Workbook stream");
            stream.write_all(&workbook_bytes).expect("write BIFF data");
        }
        compound.flush().expect("flush CFB");
        let mut cursor = compound.into_inner();
        let source_len = cursor.get_ref().len() as u64;
        cursor
            .seek(std::io::SeekFrom::Start(0))
            .expect("rewind CFB");
        let context = OfficeContext::new(None);

        let extracted = compound::read_root_stream(&mut cursor, source_len, &context, 512)
            .expect("read stream prefix")
            .expect("workbook stream");

        assert!(extracted.truncated);
        assert_eq!(extracted.bytes.len(), 512);
    }
}
