use std::collections::BTreeSet;
use std::io::{Read, Seek, SeekFrom};

use crate::preview::OfficeContext;

use super::{BiffError, BiffResult};

const CFB_SIGNATURE: [u8; 8] = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
const CFB_MAX_REGULAR_SECTOR: u32 = 0xFFFF_FFFA;
const CFB_DIFAT_SECTOR: u32 = 0xFFFF_FFFC;
const CFB_FAT_SECTOR: u32 = 0xFFFF_FFFD;
const CFB_END_OF_CHAIN: u32 = 0xFFFF_FFFE;
const CFB_FREE_SECTOR: u32 = 0xFFFF_FFFF;
const CFB_NO_STREAM: u32 = 0xFFFF_FFFF;
const MAX_CFB_FAT_SECTORS: usize = 8_192;
const MAX_CFB_DIFAT_SECTORS: usize = 4_096;
const MAX_CFB_DIRECTORY_SECTORS: usize = 1_024;
const MAX_CFB_DIRECTORY_ENTRIES: usize = 4_096;
const MAX_CFB_MINI_FAT_SECTORS: usize = 2_048;
const MAX_CFB_MINI_STREAM_BYTES: usize = 8 * 1024 * 1024;
const MAX_CFB_TOTAL_READ_BYTES: usize = 48 * 1024 * 1024;

#[derive(Clone, Copy)]
struct CfbHeader {
    major_version: u16,
    sector_size: usize,
    mini_sector_size: usize,
    directory_sector_count: usize,
    fat_sector_count: usize,
    first_directory_sector: u32,
    mini_stream_cutoff: usize,
    first_mini_fat_sector: u32,
    mini_fat_sector_count: usize,
    first_difat_sector: u32,
    difat_sector_count: usize,
}

impl CfbHeader {
    fn parse(bytes: &[u8], source_len: u64) -> Option<Self> {
        if bytes.get(..CFB_SIGNATURE.len()) != Some(CFB_SIGNATURE.as_slice()) || bytes.len() < 512 {
            return None;
        }
        let major_version = read_u16(bytes, 26)?;
        let sector_shift = read_u16(bytes, 30)?;
        let expected_sector_shift = match major_version {
            3 => 9,
            4 => 12,
            _ => return None,
        };
        if read_u16(bytes, 28)? != 0xFFFE
            || sector_shift != expected_sector_shift
            || read_u16(bytes, 32)? != 6
        {
            return None;
        }
        let sector_size = 1usize.checked_shl(u32::from(sector_shift))?;
        if source_len < sector_size as u64 {
            return None;
        }
        let directory_sector_count = usize::try_from(read_u32(bytes, 40)?).ok()?;
        if (major_version == 3 && directory_sector_count != 0)
            || directory_sector_count > MAX_CFB_DIRECTORY_SECTORS
            || (major_version == 4 && directory_sector_count == 0)
        {
            return None;
        }
        let fat_sector_count = usize::try_from(read_u32(bytes, 44)?).ok()?;
        if fat_sector_count == 0 || fat_sector_count > MAX_CFB_FAT_SECTORS {
            return None;
        }
        let first_directory_sector = read_u32(bytes, 48)?;
        if !is_regular_sector(first_directory_sector) {
            return None;
        }
        let mini_stream_cutoff = usize::try_from(read_u32(bytes, 56)?).ok()?;
        if mini_stream_cutoff != 4096 {
            return None;
        }
        let first_mini_fat_sector = read_u32(bytes, 60)?;
        let mini_fat_sector_count = usize::try_from(read_u32(bytes, 64)?).ok()?;
        if mini_fat_sector_count > MAX_CFB_MINI_FAT_SECTORS
            || (mini_fat_sector_count > 0 && !is_regular_sector(first_mini_fat_sector))
            || (mini_fat_sector_count == 0
                && !matches!(first_mini_fat_sector, CFB_END_OF_CHAIN | CFB_FREE_SECTOR))
        {
            return None;
        }
        let first_difat_sector = read_u32(bytes, 68)?;
        let difat_sector_count = usize::try_from(read_u32(bytes, 72)?).ok()?;
        if difat_sector_count > MAX_CFB_DIFAT_SECTORS
            || (difat_sector_count > 0 && !is_regular_sector(first_difat_sector))
            || (difat_sector_count == 0
                && !matches!(first_difat_sector, CFB_END_OF_CHAIN | CFB_FREE_SECTOR))
        {
            return None;
        }
        Some(Self {
            major_version,
            sector_size,
            mini_sector_size: 64,
            directory_sector_count,
            fat_sector_count,
            first_directory_sector,
            mini_stream_cutoff,
            first_mini_fat_sector,
            mini_fat_sector_count,
            first_difat_sector,
            difat_sector_count,
        })
    }
}

struct CfbSource<'a, R> {
    reader: &'a mut R,
    source_len: u64,
    context: &'a OfficeContext,
    bytes_read: usize,
}

impl<'a, R: Read + Seek> CfbSource<'a, R> {
    fn new(reader: &'a mut R, source_len: u64, context: &'a OfficeContext) -> Self {
        Self {
            reader,
            source_len,
            context,
            bytes_read: 0,
        }
    }

    fn read_at(&mut self, offset: u64, length: usize) -> BiffResult<Vec<u8>> {
        self.context.check_cancelled()?;
        let end = offset
            .checked_add(u64::try_from(length).map_err(|_| BiffError::Malformed)?)
            .ok_or(BiffError::Malformed)?;
        if end > self.source_len {
            return Err(BiffError::Malformed);
        }
        self.bytes_read = self
            .bytes_read
            .checked_add(length)
            .ok_or(BiffError::BudgetExhausted)?;
        if self.bytes_read > MAX_CFB_TOTAL_READ_BYTES {
            return Err(BiffError::BudgetExhausted);
        }
        self.reader
            .seek(SeekFrom::Start(offset))
            .map_err(|_| BiffError::Malformed)?;
        let mut bytes = vec![0u8; length];
        self.reader
            .read_exact(&mut bytes)
            .map_err(|_| BiffError::Malformed)?;
        Ok(bytes)
    }

    fn sector_bytes(&mut self, header: &CfbHeader, sector: u32) -> BiffResult<Vec<u8>> {
        if !is_regular_sector(sector) {
            return Err(BiffError::Malformed);
        }
        let sector_index = u64::from(sector)
            .checked_add(1)
            .ok_or(BiffError::Malformed)?;
        let offset = sector_index
            .checked_mul(header.sector_size as u64)
            .ok_or(BiffError::Malformed)?;
        self.read_at(offset, header.sector_size)
    }
}

#[derive(Clone)]
struct CfbDirectoryEntry {
    name: String,
    object_type: u8,
    left_sibling: u32,
    right_sibling: u32,
    child: u32,
    start_sector: u32,
    size: u64,
}

pub(super) struct CfbRootStream {
    pub(super) bytes: Vec<u8>,
    pub(super) truncated: bool,
}

pub(super) fn read_root_stream<R: Read + Seek>(
    reader: &mut R,
    source_len: u64,
    context: &OfficeContext,
    max_stream_bytes: usize,
) -> BiffResult<Option<CfbRootStream>> {
    let mut source = CfbSource::new(reader, source_len, context);
    let header_bytes = source.read_at(0, 512)?;
    let Some(header) = CfbHeader::parse(&header_bytes, source_len) else {
        return Ok(None);
    };
    let Some(fat) = read_fat(&mut source, &header, &header_bytes)? else {
        return Ok(None);
    };
    let Some(directory_bytes) = read_regular_chain(
        &mut source,
        &header,
        &fat,
        header.first_directory_sector,
        None,
        MAX_CFB_DIRECTORY_SECTORS,
        MAX_CFB_DIRECTORY_SECTORS * header.sector_size,
    )?
    else {
        return Ok(None);
    };
    if header.major_version == 4
        && directory_bytes.len()
            != header
                .directory_sector_count
                .checked_mul(header.sector_size)
                .ok_or(BiffError::Malformed)?
    {
        return Ok(None);
    }
    let Some(entries) = parse_directory_entries(&directory_bytes, header.major_version) else {
        return Ok(None);
    };
    let Some(root) = entries.first().cloned() else {
        return Ok(None);
    };
    if root.object_type != 5 || !root.name.eq_ignore_ascii_case("Root Entry") {
        return Ok(None);
    }
    let Some(root_children) = tree_children(&entries, root.child) else {
        return Ok(None);
    };
    let Some(workbook) = root_children.iter().find_map(|index| {
        entries
            .get(*index)
            .filter(|entry| {
                entry.object_type == 2
                    && (entry.name.eq_ignore_ascii_case("Workbook")
                        || entry.name.eq_ignore_ascii_case("Book"))
            })
            .cloned()
    }) else {
        return Ok(None);
    };

    let stream_size = usize::try_from(workbook.size).map_err(|_| BiffError::Malformed)?;
    if stream_size == 0 {
        return Ok(Some(CfbRootStream {
            bytes: Vec::new(),
            truncated: false,
        }));
    }
    if stream_size < header.mini_stream_cutoff {
        if header.mini_fat_sector_count == 0 {
            return Ok(None);
        }
        let mini_fat_bytes = header
            .mini_fat_sector_count
            .checked_mul(header.sector_size)
            .ok_or(BiffError::Malformed)?;
        let Some(raw_mini_fat) = read_regular_chain(
            &mut source,
            &header,
            &fat,
            header.first_mini_fat_sector,
            Some(mini_fat_bytes),
            MAX_CFB_MINI_FAT_SECTORS,
            MAX_CFB_MINI_FAT_SECTORS * header.sector_size,
        )?
        else {
            return Ok(None);
        };
        let mini_fat = raw_mini_fat
            .chunks_exact(4)
            .map(|chunk| u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]]))
            .collect::<Vec<_>>();
        let root_size = usize::try_from(root.size).map_err(|_| BiffError::Malformed)?;
        if root_size > MAX_CFB_MINI_STREAM_BYTES {
            return Err(BiffError::BudgetExhausted);
        }
        let Some(mini_stream) = read_regular_chain(
            &mut source,
            &header,
            &fat,
            root.start_sector,
            Some(root_size),
            MAX_CFB_MINI_STREAM_BYTES / header.sector_size.max(1),
            MAX_CFB_MINI_STREAM_BYTES,
        )?
        else {
            return Ok(None);
        };
        let mini_sectors = stream_size
            .checked_add(header.mini_sector_size - 1)
            .ok_or(BiffError::Malformed)?
            / header.mini_sector_size;
        return read_mini_chain(
            &mini_stream,
            &mini_fat,
            header.mini_sector_size,
            workbook.start_sector,
            stream_size,
            mini_sectors,
        )
        .map(|bytes| {
            bytes.map(|bytes| CfbRootStream {
                bytes,
                truncated: false,
            })
        });
    }

    read_regular_chain_prefix(
        &mut source,
        &header,
        &fat,
        workbook.start_sector,
        stream_size,
        max_stream_bytes,
    )
    .map(|bytes| {
        bytes.map(|bytes| CfbRootStream {
            truncated: stream_size > bytes.len(),
            bytes,
        })
    })
}

fn read_regular_chain_prefix(
    source: &mut CfbSource<'_, impl Read + Seek>,
    header: &CfbHeader,
    fat: &[u32],
    start_sector: u32,
    total_size: usize,
    max_bytes: usize,
) -> BiffResult<Option<Vec<u8>>> {
    if total_size == 0 {
        return Ok(Some(Vec::new()));
    }
    let read_bytes = total_size.min(max_bytes);
    if read_bytes == 0 {
        return Ok(Some(Vec::new()));
    }
    let required_sectors = read_bytes
        .checked_add(header.sector_size - 1)
        .map(|value| value / header.sector_size)
        .ok_or(BiffError::Malformed)?;
    let mut output = Vec::with_capacity(read_bytes);
    let mut visited = BTreeSet::new();
    let mut current = start_sector;
    for _ in 0..required_sectors {
        if !is_regular_sector(current) || !visited.insert(current) {
            return Ok(None);
        }
        let sector_bytes = source.sector_bytes(header, current)?;
        let take = read_bytes
            .saturating_sub(output.len())
            .min(header.sector_size);
        output.extend_from_slice(sector_bytes.get(..take).ok_or(BiffError::Malformed)?);
        if output.len() == read_bytes {
            return Ok(Some(output));
        }
        current = *fat
            .get(usize::try_from(current).map_err(|_| BiffError::Malformed)?)
            .ok_or(BiffError::Malformed)?;
    }
    Ok(None)
}

fn read_fat(
    source: &mut CfbSource<'_, impl Read + Seek>,
    header: &CfbHeader,
    header_bytes: &[u8],
) -> BiffResult<Option<Vec<u32>>> {
    let mut fat_sector_ids = Vec::with_capacity(header.fat_sector_count);
    let mut seen_fat_sectors = BTreeSet::new();
    for index in 0..109usize {
        let offset = 76usize
            .checked_add(index.checked_mul(4).ok_or(BiffError::Malformed)?)
            .ok_or(BiffError::Malformed)?;
        let sector = read_u32(header_bytes, offset).ok_or(BiffError::Malformed)?;
        if sector == CFB_FREE_SECTOR {
            continue;
        }
        if fat_sector_ids.len() >= header.fat_sector_count
            || !is_regular_sector(sector)
            || !seen_fat_sectors.insert(sector)
        {
            return Ok(None);
        }
        fat_sector_ids.push(sector);
    }

    let mut difat_sector_ids = Vec::with_capacity(header.difat_sector_count);
    let mut seen_difat_sectors = BTreeSet::new();
    let mut current_difat = header.first_difat_sector;
    for _ in 0..header.difat_sector_count {
        if !is_regular_sector(current_difat) || !seen_difat_sectors.insert(current_difat) {
            return Ok(None);
        }
        difat_sector_ids.push(current_difat);
        let sector_bytes = source.sector_bytes(header, current_difat)?;
        let entry_count = header
            .sector_size
            .checked_div(4)
            .and_then(|count| count.checked_sub(1))
            .ok_or(BiffError::Malformed)?;
        for index in 0..entry_count {
            if fat_sector_ids.len() >= header.fat_sector_count {
                break;
            }
            let sector = read_u32(&sector_bytes, index * 4).ok_or(BiffError::Malformed)?;
            if sector == CFB_FREE_SECTOR {
                continue;
            }
            if !is_regular_sector(sector) || !seen_fat_sectors.insert(sector) {
                return Ok(None);
            }
            fat_sector_ids.push(sector);
        }
        current_difat =
            read_u32(&sector_bytes, header.sector_size - 4).ok_or(BiffError::Malformed)?;
    }
    if current_difat != CFB_END_OF_CHAIN || fat_sector_ids.len() != header.fat_sector_count {
        return Ok(None);
    }

    let entries_per_sector = header.sector_size / 4;
    let mut fat = Vec::with_capacity(header.fat_sector_count * entries_per_sector);
    for sector in &fat_sector_ids {
        let sector_bytes = source.sector_bytes(header, *sector)?;
        fat.extend(
            sector_bytes
                .chunks_exact(4)
                .map(|chunk| u32::from_le_bytes([chunk[0], chunk[1], chunk[2], chunk[3]])),
        );
    }
    for sector in fat_sector_ids {
        if fat.get(usize::try_from(sector).map_err(|_| BiffError::Malformed)?)
            != Some(&CFB_FAT_SECTOR)
        {
            return Ok(None);
        }
    }
    for sector in difat_sector_ids {
        if fat.get(usize::try_from(sector).map_err(|_| BiffError::Malformed)?)
            != Some(&CFB_DIFAT_SECTOR)
        {
            return Ok(None);
        }
    }
    Ok(Some(fat))
}

fn read_regular_chain(
    source: &mut CfbSource<'_, impl Read + Seek>,
    header: &CfbHeader,
    fat: &[u32],
    start_sector: u32,
    expected_bytes: Option<usize>,
    max_sectors: usize,
    max_bytes: usize,
) -> BiffResult<Option<Vec<u8>>> {
    if expected_bytes == Some(0) {
        return Ok(matches!(start_sector, CFB_END_OF_CHAIN | CFB_FREE_SECTOR).then(Vec::new));
    }
    if expected_bytes.is_some_and(|size| size > max_bytes) {
        return Err(BiffError::BudgetExhausted);
    }
    let required_sectors = match expected_bytes {
        Some(size) => {
            let count = size
                .checked_add(header.sector_size - 1)
                .map(|value| value / header.sector_size)
                .ok_or(BiffError::Malformed)?;
            if count == 0 || count > max_sectors {
                return Ok(None);
            }
            Some(count)
        }
        None => None,
    };
    let mut output = Vec::with_capacity(expected_bytes.unwrap_or(0).min(max_bytes));
    let mut visited = BTreeSet::new();
    let mut current = start_sector;
    for index in 0..max_sectors {
        if !is_regular_sector(current) || !visited.insert(current) {
            return Ok(None);
        }
        let sector_bytes = source.sector_bytes(header, current)?;
        let take = expected_bytes
            .map(|size| size.saturating_sub(output.len()).min(header.sector_size))
            .unwrap_or(header.sector_size);
        if output
            .len()
            .checked_add(take)
            .is_none_or(|length| length > max_bytes)
        {
            return Err(BiffError::BudgetExhausted);
        }
        output.extend_from_slice(sector_bytes.get(..take).ok_or(BiffError::Malformed)?);
        let next = *fat
            .get(usize::try_from(current).map_err(|_| BiffError::Malformed)?)
            .ok_or(BiffError::Malformed)?;
        if let Some(required) = required_sectors {
            if index + 1 == required {
                return Ok((next == CFB_END_OF_CHAIN).then_some(output));
            }
            if index + 1 > required || !is_regular_sector(next) {
                return Ok(None);
            }
        } else if next == CFB_END_OF_CHAIN {
            return Ok(Some(output));
        } else if !is_regular_sector(next) {
            return Ok(None);
        }
        current = next;
    }
    Ok(None)
}

fn read_mini_chain(
    mini_stream: &[u8],
    mini_fat: &[u32],
    mini_sector_size: usize,
    start_sector: u32,
    expected_bytes: usize,
    required_sectors: usize,
) -> BiffResult<Option<Vec<u8>>> {
    if expected_bytes == 0 {
        return Ok(matches!(start_sector, CFB_END_OF_CHAIN | CFB_FREE_SECTOR).then(Vec::new));
    }
    if required_sectors == 0 {
        return Ok(None);
    }
    let mut output = Vec::with_capacity(expected_bytes);
    let mut visited = BTreeSet::new();
    let mut current = start_sector;
    for index in 0..required_sectors {
        if !is_regular_sector(current) || !visited.insert(current) {
            return Ok(None);
        }
        let mini_index = usize::try_from(current).map_err(|_| BiffError::Malformed)?;
        let offset = mini_index
            .checked_mul(mini_sector_size)
            .ok_or(BiffError::Malformed)?;
        let take = expected_bytes
            .saturating_sub(output.len())
            .min(mini_sector_size);
        output.extend_from_slice(
            mini_stream
                .get(offset..offset.checked_add(take).ok_or(BiffError::Malformed)?)
                .ok_or(BiffError::Malformed)?,
        );
        let next = *mini_fat.get(mini_index).ok_or(BiffError::Malformed)?;
        if index + 1 == required_sectors {
            return Ok((next == CFB_END_OF_CHAIN).then_some(output));
        }
        if !is_regular_sector(next) {
            return Ok(None);
        }
        current = next;
    }
    Ok(None)
}

fn parse_directory_entries(bytes: &[u8], major_version: u16) -> Option<Vec<CfbDirectoryEntry>> {
    let mut entries = Vec::new();
    for chunk in bytes.chunks_exact(128) {
        if entries.len() >= MAX_CFB_DIRECTORY_ENTRIES {
            return None;
        }
        let object_type = chunk[66];
        if object_type == 0 {
            entries.push(CfbDirectoryEntry {
                name: String::new(),
                object_type: 0,
                left_sibling: CFB_NO_STREAM,
                right_sibling: CFB_NO_STREAM,
                child: CFB_NO_STREAM,
                start_sector: CFB_END_OF_CHAIN,
                size: 0,
            });
            continue;
        }
        if !matches!(object_type, 1 | 2 | 5) {
            return None;
        }
        let name_len = usize::from(read_u16(chunk, 64)?);
        if !(2..=64).contains(&name_len)
            || name_len % 2 != 0
            || chunk.get(name_len.checked_sub(2)?..name_len) != Some([0, 0].as_slice())
        {
            return None;
        }
        let units = chunk
            .get(..name_len.checked_sub(2)?)?
            .chunks_exact(2)
            .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
            .collect::<Vec<_>>();
        let name = String::from_utf16(&units).ok()?;
        if name.is_empty() {
            return None;
        }
        let size = if major_version == 3 {
            u64::from(read_u32(chunk, 120)?)
        } else {
            read_u64(chunk, 120)?
        };
        entries.push(CfbDirectoryEntry {
            name,
            object_type,
            left_sibling: read_u32(chunk, 68)?,
            right_sibling: read_u32(chunk, 72)?,
            child: read_u32(chunk, 76)?,
            start_sector: read_u32(chunk, 116)?,
            size,
        });
    }
    (!entries.is_empty()).then_some(entries)
}

fn tree_children(entries: &[CfbDirectoryEntry], root: u32) -> Option<Vec<usize>> {
    if root == CFB_NO_STREAM {
        return Some(Vec::new());
    }
    let mut children = Vec::new();
    let mut stack = vec![root];
    let mut visited = BTreeSet::new();
    while let Some(stream_id) = stack.pop() {
        if stream_id == CFB_NO_STREAM {
            continue;
        }
        if children.len() >= MAX_CFB_DIRECTORY_ENTRIES || !visited.insert(stream_id) {
            return None;
        }
        let index = usize::try_from(stream_id).ok()?;
        if index == 0 {
            return None;
        }
        let entry = entries.get(index)?;
        if entry.object_type == 0 {
            return None;
        }
        children.push(index);
        stack.push(entry.right_sibling);
        stack.push(entry.left_sibling);
    }
    Some(children)
}

fn is_regular_sector(sector: u32) -> bool {
    sector <= CFB_MAX_REGULAR_SECTOR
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

fn read_u64(data: &[u8], offset: usize) -> Option<u64> {
    Some(u64::from_le_bytes(
        data.get(offset..offset + 8)?.try_into().ok()?,
    ))
}
