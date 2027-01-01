use std::borrow::Cow;
use std::collections::HashSet;
use std::ffi::c_void;
use std::fs::{self, File, OpenOptions};
use std::io::{self, BufReader, BufWriter, Read};
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicI32, AtomicU64, AtomicUsize, Ordering};
use std::sync::Mutex;

use bzip2::read::MultiBzDecoder;
use encoding_rs::GB18030;
use flate2::read::{DeflateDecoder, MultiGzDecoder};
use flate2::Crc;
use tar::{Archive as TarArchive, EntryType};
use zip::result::ZipError;
use zip::{CompressionMethod, ZipArchive};

use crate::{
    ffi_guard, slice_from_raw_parts_checked, PCL_ERR_INVALID_ARG, PCL_ERR_INVALID_FORMAT,
    PCL_ERR_IO, PCL_OK,
};

const COPY_BUF_SIZE: usize = 64 * 1024;
const ZIP_READ_BUF_SIZE: usize = 64 * 1024;
const STREAM_READ_BUF_SIZE: usize = 128 * 1024;
const ZIP_IN_MEMORY_LIMIT: u64 = 256 * 1024;
const DEFAULT_MAX_ZIP_WORKERS: usize = 4;
const EXPLICIT_MAX_ZIP_WORKERS: usize = 16;
const PARALLEL_JOB_THRESHOLD: usize = 32;

pub type PclProgressCallback =
    Option<unsafe extern "C" fn(done: u64, total: u64, user_data: *mut c_void)>;

struct ProgressReporter {
    cb: PclProgressCallback,
    user_data: usize,
    total: u64,
    // 串行化节流回调，保证跨 rayon 线程时严格单调递增且不并发重入托管回调。
    last_percent: Mutex<u64>,
    done: AtomicU64,
}

impl ProgressReporter {
    fn new(cb: PclProgressCallback, user_data: *mut c_void, total: u64) -> Self {
        Self {
            cb,
            user_data: user_data as usize,
            total,
            last_percent: Mutex::new(0),
            done: AtomicU64::new(0),
        }
    }

    fn set_done(&self, value: u64) {
        let Some(cb) = self.cb else { return };
        if self.total == 0 {
            return;
        }
        let clamped = value.min(self.total);
        self.done.store(clamped, Ordering::Relaxed);
        let pct = (clamped.saturating_mul(100)) / self.total;
        let mut last = self.last_percent.lock().unwrap_or_else(|e| e.into_inner());
        if pct > *last {
            *last = pct;
            unsafe {
                cb(clamped, self.total, self.user_data as *mut c_void);
            }
        }
    }

    fn increment(&self, delta: u64) {
        if self.cb.is_none() || self.total == 0 {
            return;
        }
        let current = self.done.fetch_add(delta, Ordering::Relaxed).saturating_add(delta);
        let clamped = current.min(self.total);
        let pct = (clamped.saturating_mul(100)) / self.total;
        let mut last = self.last_percent.lock().unwrap_or_else(|e| e.into_inner());
        if pct > *last {
            *last = pct;
            if let Some(cb) = self.cb {
                unsafe {
                    cb(clamped, self.total, self.user_data as *mut c_void);
                }
            }
        }
    }

    fn finish(&self) {
        let Some(cb) = self.cb else { return };
        let mut last = self.last_percent.lock().unwrap_or_else(|e| e.into_inner());
        if *last < 100 || self.total == 0 {
            *last = 100;
            let total = self.total;
            unsafe {
                cb(total, total, self.user_data as *mut c_void);
            }
        }
    }
}

struct CountingReader<'a, R: Read> {
    inner: R,
    reporter: &'a ProgressReporter,
    accum: u64,
}

impl<'a, R: Read> CountingReader<'a, R> {
    fn new(inner: R, reporter: &'a ProgressReporter) -> Self {
        Self {
            inner,
            reporter,
            accum: 0,
        }
    }
}

impl<R: Read> Read for CountingReader<'_, R> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        let n = self.inner.read(buf)?;
        if n > 0 {
            self.accum = self.accum.saturating_add(n as u64);
            self.reporter.set_done(self.accum);
        }
        Ok(n)
    }
}

fn utf16_to_path_buf(wide: &[u16]) -> Result<PathBuf, i32> {
    if wide.is_empty() {
        return Err(PCL_ERR_INVALID_ARG);
    }
    #[cfg(windows)]
    {
        use std::ffi::OsString;
        use std::os::windows::ffi::OsStringExt;
        Ok(PathBuf::from(OsString::from_wide(wide)))
    }
    #[cfg(not(windows))]
    {
        let s = String::from_utf16(wide).map_err(|_| PCL_ERR_INVALID_ARG)?;
        Ok(PathBuf::from(s))
    }
}

fn open_file_shared_read(path: &Path) -> Result<File, i32> {
    let mut opts = OpenOptions::new();
    opts.read(true);
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        opts.share_mode(0x7);
    }
    opts.open(path).map_err(|_| PCL_ERR_IO)
}

fn normalize_dest_root(dest_dir: &Path) -> Result<PathBuf, i32> {
    fs::create_dir_all(dest_dir).map_err(|_| PCL_ERR_IO)?;
    std::path::absolute(dest_dir).map_err(|_| PCL_ERR_IO)
}

fn decode_zip_entry_name(raw: &[u8]) -> Cow<'_, str> {
    if let Ok(utf8) = std::str::from_utf8(raw) {
        return Cow::Borrowed(utf8);
    }
    let (decoded, _, _) = GB18030.decode(raw);
    decoded
}

fn sanitize_relative_path(dest_root: &Path, raw_name: &str) -> Result<Option<PathBuf>, i32> {
    if raw_name.contains('\0') {
        return Err(PCL_ERR_INVALID_FORMAT);
    }

    let normalized = raw_name.replace('\\', "/");
    if normalized.starts_with('/') {
        return Err(PCL_ERR_INVALID_FORMAT);
    }

    let mut components: Vec<&str> = Vec::new();
    for (idx, seg) in normalized.split('/').enumerate() {
        if seg.is_empty() || seg == "." {
            continue;
        }
        if idx == 0 && seg.contains(':') {
            return Err(PCL_ERR_INVALID_FORMAT);
        }
        if seg == ".." {
            if components.pop().is_none() {
                return Err(PCL_ERR_INVALID_FORMAT);
            }
            continue;
        }
        if seg.contains(':') {
            return Err(PCL_ERR_INVALID_FORMAT);
        }
        components.push(seg);
    }

    if components.is_empty() {
        return Ok(None);
    }

    let mut target = dest_root.to_path_buf();
    for seg in &components {
        target.push(seg);
    }

    for comp in target.strip_prefix(dest_root).map_err(|_| PCL_ERR_INVALID_FORMAT)?.components() {
        match comp {
            Component::Normal(_) => {}
            _ => return Err(PCL_ERR_INVALID_FORMAT),
        }
    }

    if !target.starts_with(dest_root) {
        return Err(PCL_ERR_INVALID_FORMAT);
    }

    Ok(Some(target))
}

fn map_zip_error(err: ZipError) -> i32 {
    match err {
        ZipError::Io(_) => PCL_ERR_IO,
        _ => PCL_ERR_INVALID_FORMAT,
    }
}

fn map_io_error(err: &io::Error) -> i32 {
    match err.kind() {
        io::ErrorKind::InvalidData | io::ErrorKind::UnexpectedEof => PCL_ERR_INVALID_FORMAT,
        _ => PCL_ERR_IO,
    }
}

enum ZipJobKind {
    Stored {
        data_start: u64,
        size: u64,
        crc32: u32,
    },
    Deflated {
        data_start: u64,
        compressed_size: u64,
        uncompressed_size: u64,
        crc32: u32,
    },
}

struct ZipFileJob {
    dest_path: PathBuf,
    kind: ZipJobKind,
}

struct ZipFallbackJob {
    index: usize,
    dest_path: PathBuf,
    uncompressed_size: u64,
}

fn read_at_once(file: &File, offset: u64, buf: &mut [u8]) -> io::Result<usize> {
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileExt;
        file.seek_read(buf, offset)
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::FileExt;
        file.read_at(buf, offset)
    }
    #[cfg(not(any(windows, unix)))]
    {
        let _ = (file, offset, buf);
        Err(io::Error::new(
            io::ErrorKind::Unsupported,
            "positional read not supported",
        ))
    }
}

fn read_exact_at(file: &File, mut offset: u64, mut buf: &mut [u8]) -> Result<(), i32> {
    while !buf.is_empty() {
        let n = read_at_once(file, offset, buf).map_err(|e| map_io_error(&e))?;
        if n == 0 {
            return Err(PCL_ERR_INVALID_FORMAT);
        }
        offset = offset.saturating_add(n as u64);
        buf = &mut buf[n..];
    }
    Ok(())
}

struct PositionalSliceReader<'a> {
    file: &'a File,
    offset: u64,
    remaining: u64,
}

impl Read for PositionalSliceReader<'_> {
    fn read(&mut self, buf: &mut [u8]) -> io::Result<usize> {
        if self.remaining == 0 || buf.is_empty() {
            return Ok(0);
        }
        let max_len = (self.remaining.min(buf.len() as u64)) as usize;
        let n = read_at_once(self.file, self.offset, &mut buf[..max_len])?;
        if n == 0 {
            return Err(io::Error::new(
                io::ErrorKind::UnexpectedEof,
                "truncated zip entry stream",
            ));
        }
        self.offset = self.offset.saturating_add(n as u64);
        self.remaining -= n as u64;
        Ok(n)
    }
}

fn write_and_crc<R: Read>(
    reader: &mut R,
    writer: &mut impl io::Write,
    buf: &mut [u8],
    expected_crc: u32,
) -> Result<(), i32> {
    let mut crc = Crc::new();
    loop {
        let n = reader.read(buf).map_err(|e| map_io_error(&e))?;
        if n == 0 {
            break;
        }
        crc.update(&buf[..n]);
        writer.write_all(&buf[..n]).map_err(|_| PCL_ERR_IO)?;
    }
    if crc.sum() != expected_crc {
        return Err(PCL_ERR_INVALID_FORMAT);
    }
    Ok(())
}

fn run_zip_job(
    zip_file: &File,
    job: &ZipFileJob,
    comp_buf: &mut Vec<u8>,
    io_buf: &mut [u8],
) -> Result<(), i32> {
    match job.kind {
        ZipJobKind::Stored {
            data_start,
            size,
            crc32,
        } => {
            if size == 0 {
                if crc32 != 0 {
                    return Err(PCL_ERR_INVALID_FORMAT);
                }
                File::create(&job.dest_path).map_err(|_| PCL_ERR_IO)?;
                return Ok(());
            }

            let out = File::create(&job.dest_path).map_err(|_| PCL_ERR_IO)?;
            if size <= ZIP_IN_MEMORY_LIMIT {
                let len = size as usize;
                comp_buf.resize(len, 0);
                read_exact_at(zip_file, data_start, &mut comp_buf[..len])?;
                let mut crc = Crc::new();
                crc.update(&comp_buf[..len]);
                if crc.sum() != crc32 {
                    return Err(PCL_ERR_INVALID_FORMAT);
                }
                let mut writer = out;
                io::Write::write_all(&mut writer, &comp_buf[..len]).map_err(|_| PCL_ERR_IO)?;
            } else {
                let mut reader = PositionalSliceReader {
                    file: zip_file,
                    offset: data_start,
                    remaining: size,
                };
                let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
                write_and_crc(&mut reader, &mut writer, io_buf, crc32)?;
                io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;
            }
            Ok(())
        }
        ZipJobKind::Deflated {
            data_start,
            compressed_size,
            uncompressed_size,
            crc32,
        } => {
            let out = File::create(&job.dest_path).map_err(|_| PCL_ERR_IO)?;
            if compressed_size <= ZIP_IN_MEMORY_LIMIT {
                let len = compressed_size as usize;
                comp_buf.resize(len, 0);
                read_exact_at(zip_file, data_start, &mut comp_buf[..len])?;
                let mut decoder = DeflateDecoder::new(&comp_buf[..len]);
                if uncompressed_size == 0 {
                    let mut crc = Crc::new();
                    loop {
                        let n = decoder.read(io_buf).map_err(|e| map_io_error(&e))?;
                        if n == 0 {
                            break;
                        }
                        crc.update(&io_buf[..n]);
                        let mut writer = &out;
                        io::Write::write_all(&mut writer, &io_buf[..n]).map_err(|_| PCL_ERR_IO)?;
                    }
                    if crc.sum() != crc32 {
                        return Err(PCL_ERR_INVALID_FORMAT);
                    }
                } else {
                    let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
                    write_and_crc(&mut decoder, &mut writer, io_buf, crc32)?;
                    io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;
                }
            } else {
                let slice_reader = PositionalSliceReader {
                    file: zip_file,
                    offset: data_start,
                    remaining: compressed_size,
                };
                let mut decoder = DeflateDecoder::new(BufReader::with_capacity(COPY_BUF_SIZE, slice_reader));
                let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
                write_and_crc(&mut decoder, &mut writer, io_buf, crc32)?;
                io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;
            }
            Ok(())
        }
    }
}

fn extract_zip_impl(
    zip_path: &Path,
    dest_dir: &Path,
    max_threads: u32,
    reporter: &ProgressReporter,
) -> Result<(), i32> {
    let dest_root = normalize_dest_root(dest_dir)?;

    let mut dirs_to_create: HashSet<PathBuf> = HashSet::new();
    let mut jobs: Vec<ZipFileJob> = Vec::new();
    let mut fallback_jobs: Vec<ZipFallbackJob> = Vec::new();

    let zip_file = {
        let file = open_file_shared_read(zip_path)?;
        let file_len = file.metadata().map_err(|_| PCL_ERR_IO)?.len();
        let reader = BufReader::with_capacity(ZIP_READ_BUF_SIZE, file);
        let mut archive = ZipArchive::new(reader).map_err(map_zip_error)?;
        let len = archive.len();
        jobs.reserve(len);

        for idx in 0..len {
            let entry = archive.by_index_raw(idx).map_err(map_zip_error)?;
            let name = decode_zip_entry_name(entry.name_raw());
            let is_dir_name = name.ends_with('/') || name.ends_with('\\');
            let unix_mode = entry.unix_mode();
            let is_symlink = unix_mode.is_some_and(|m| (m & 0o170000) == 0o120000);
            let is_dir = is_dir_name || entry.is_dir();

            let Some(dest_path) = sanitize_relative_path(&dest_root, name.as_ref())? else {
                continue;
            };

            if is_symlink {
                continue;
            }

            if is_dir {
                dirs_to_create.insert(dest_path);
                continue;
            }

            if let Some(parent) = dest_path.parent()
                && parent != dest_root
            {
                dirs_to_create.insert(parent.to_path_buf());
            }

            let method = entry.compression();
            let encrypted = entry.encrypted();
            let compressed_size = entry.compressed_size();
            let uncompressed_size = entry.size();
            let crc32 = entry.crc32();
            let data_start = entry.data_start();
            let in_bounds = data_start
                .checked_add(compressed_size)
                .is_some_and(|end| end <= file_len);

            if !encrypted && in_bounds {
                match method {
                    CompressionMethod::Stored if compressed_size == uncompressed_size => {
                        jobs.push(ZipFileJob {
                            dest_path,
                            kind: ZipJobKind::Stored {
                                data_start,
                                size: uncompressed_size,
                                crc32,
                            },
                        });
                        continue;
                    }
                    CompressionMethod::Deflated => {
                        jobs.push(ZipFileJob {
                            dest_path,
                            kind: ZipJobKind::Deflated {
                                data_start,
                                compressed_size,
                                uncompressed_size,
                                crc32,
                            },
                        });
                        continue;
                    }
                    _ => {}
                }
            }

            fallback_jobs.push(ZipFallbackJob {
                index: idx,
                dest_path,
                uncompressed_size,
            });
        }

        archive.into_inner().into_inner()
    };

    let mut sorted_dirs: Vec<PathBuf> = dirs_to_create.into_iter().collect();
    sorted_dirs.sort_unstable();
    for dir in &sorted_dirs {
        fs::create_dir_all(dir).map_err(|_| PCL_ERR_IO)?;
    }

    let total_files = (jobs.len() + fallback_jobs.len()) as u64;
    if total_files == 0 {
        reporter.finish();
        return Ok(());
    }

    let file_reporter = ProgressReporter {
        cb: reporter.cb,
        user_data: reporter.user_data,
        total: total_files,
        last_percent: Mutex::new(0),
        done: AtomicU64::new(0),
    };

    if !jobs.is_empty() {
        let worker_count = if jobs.len() <= PARALLEL_JOB_THRESHOLD {
            1
        } else if max_threads > 0 {
            (max_threads as usize)
                .min(EXPLICIT_MAX_ZIP_WORKERS)
                .min(jobs.len())
        } else {
            // 默认限制在 4 线程，避免 Windows NTFS 目录锁与实时扫描过滤驱动争用。
            std::thread::available_parallelism()
                .map(|n| n.get())
                .unwrap_or(DEFAULT_MAX_ZIP_WORKERS)
                .min(DEFAULT_MAX_ZIP_WORKERS)
                .min(jobs.len())
        };

        if worker_count <= 1 {
            let mut comp_buf = Vec::new();
            let mut io_buf = vec![0u8; COPY_BUF_SIZE];
            for job in &jobs {
                run_zip_job(&zip_file, job, &mut comp_buf, &mut io_buf)?;
                file_reporter.increment(1);
            }
        } else {
            let next_idx = AtomicUsize::new(0);
            let first_err = AtomicI32::new(PCL_OK);
            let jobs_ref = jobs.as_slice();
            let zip_ref = &zip_file;
            let reporter_ref = &file_reporter;

            std::thread::scope(|scope| {
                for _ in 0..worker_count {
                    scope.spawn(|| {
                        let mut comp_buf = Vec::new();
                        let mut io_buf = vec![0u8; COPY_BUF_SIZE];
                        loop {
                            if first_err.load(Ordering::Relaxed) != PCL_OK {
                                break;
                            }
                            let idx = next_idx.fetch_add(1, Ordering::Relaxed);
                            if idx >= jobs_ref.len() {
                                break;
                            }
                            if let Err(code) = run_zip_job(zip_ref, &jobs_ref[idx], &mut comp_buf, &mut io_buf) {
                                let _ = first_err.compare_exchange(
                                    PCL_OK,
                                    code,
                                    Ordering::AcqRel,
                                    Ordering::Relaxed,
                                );
                                break;
                            }
                            reporter_ref.increment(1);
                        }
                    });
                }
            });

            let err = first_err.load(Ordering::Acquire);
            if err != PCL_OK {
                return Err(err);
            }
        }
    }

    if !fallback_jobs.is_empty() {
        let reader = BufReader::with_capacity(ZIP_READ_BUF_SIZE, zip_file);
        let mut archive = ZipArchive::new(reader).map_err(map_zip_error)?;
        let mut buf = vec![0u8; COPY_BUF_SIZE];
        for job in &fallback_jobs {
            let mut entry = archive.by_index(job.index).map_err(map_zip_error)?;
            let out = File::create(&job.dest_path).map_err(|_| PCL_ERR_IO)?;
            if job.uncompressed_size == 0 {
                let mut writer = out;
                copy_with_buf(&mut entry, &mut writer, &mut buf)?;
            } else {
                let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
                copy_with_buf(&mut entry, &mut writer, &mut buf)?;
                io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;
            }
            file_reporter.increment(1);
        }
    }

    file_reporter.finish();
    Ok(())
}

fn copy_with_buf<R: Read, W: io::Write>(
    reader: &mut R,
    writer: &mut W,
    buf: &mut [u8],
) -> Result<u64, i32> {
    let mut written = 0u64;
    loop {
        let n = reader.read(buf).map_err(|e| map_io_error(&e))?;
        if n == 0 {
            break;
        }
        writer.write_all(&buf[..n]).map_err(|_| PCL_ERR_IO)?;
        written = written.saturating_add(n as u64);
    }
    Ok(written)
}

fn extract_tar_from_reader<R: Read>(reader: R, dest_dir: &Path) -> Result<(), i32> {
    let dest_root = normalize_dest_root(dest_dir)?;
    let mut archive = TarArchive::new(reader);
    let entries = archive.entries().map_err(|e| map_io_error(&e))?;
    let mut buf = vec![0u8; COPY_BUF_SIZE];

    for entry_res in entries {
        let mut entry = entry_res.map_err(|e| map_io_error(&e))?;
        let entry_type = entry.header().entry_type();

        let path_bytes = entry.path_bytes();
        let path_str = decode_zip_entry_name(&path_bytes);
        let Some(dest_path) = sanitize_relative_path(&dest_root, path_str.as_ref())? else {
            continue;
        };

        match entry_type {
            EntryType::Directory => {
                fs::create_dir_all(&dest_path).map_err(|_| PCL_ERR_IO)?;
            }
            EntryType::Regular | EntryType::Continuous | EntryType::GNUSparse => {
                if let Some(parent) = dest_path.parent() {
                    fs::create_dir_all(parent).map_err(|_| PCL_ERR_IO)?;
                }
                let out = File::create(&dest_path).map_err(|_| PCL_ERR_IO)?;
                let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
                copy_with_buf(&mut entry, &mut writer, &mut buf)?;
                io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;
            }
            _ => {
                // 跳过符号链接、硬链接、设备节点等特殊条目，防止逃逸目标目录。
            }
        }
    }

    Ok(())
}

fn strip_suffix_case_insensitive<'a>(name: &'a str, suffix: &str) -> Option<&'a str> {
    if name.len() < suffix.len() {
        return None;
    }
    let split = name.len() - suffix.len();
    if name.is_char_boundary(split) && name[split..].eq_ignore_ascii_case(suffix) {
        Some(&name[..split])
    } else {
        None
    }
}

fn single_output_path(source_path: &Path, dest_root: &Path, suffix: &str) -> Result<PathBuf, i32> {
    let file_name = source_path
        .file_name()
        .and_then(|s| s.to_str())
        .ok_or(PCL_ERR_INVALID_ARG)?;
    let stripped = strip_suffix_case_insensitive(file_name, suffix).unwrap_or(file_name);
    if stripped.is_empty() {
        return Err(PCL_ERR_INVALID_FORMAT);
    }
    sanitize_relative_path(dest_root, stripped)?.ok_or(PCL_ERR_INVALID_FORMAT)
}

fn extract_gzip_impl(
    gz_path: &Path,
    dest_dir: &Path,
    reporter: &ProgressReporter,
) -> Result<(), i32> {
    let file = open_file_shared_read(gz_path)?;
    let file_len = file.metadata().map_err(|_| PCL_ERR_IO)?.len();
    if file_len == 0 {
        return Err(PCL_ERR_INVALID_FORMAT);
    }

    let file_reporter = ProgressReporter {
        cb: reporter.cb,
        user_data: reporter.user_data,
        total: file_len,
        last_percent: Mutex::new(0),
        done: AtomicU64::new(0),
    };

    let file_name = gz_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    let is_tar_gz = file_name.ends_with(".tar.gz") || file_name.ends_with(".tgz");

    let counting = CountingReader::new(BufReader::with_capacity(STREAM_READ_BUF_SIZE, file), &file_reporter);
    let mut decoder = MultiGzDecoder::new(counting);

    if is_tar_gz {
        extract_tar_from_reader(decoder, dest_dir)?;
    } else {
        let dest_root = normalize_dest_root(dest_dir)?;
        let output_path = single_output_path(gz_path, &dest_root, ".gz")?;
        if let Some(parent) = output_path.parent() {
            fs::create_dir_all(parent).map_err(|_| PCL_ERR_IO)?;
        }
        let out = File::create(&output_path).map_err(|_| PCL_ERR_IO)?;
        let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
        let mut buf = vec![0u8; COPY_BUF_SIZE];
        copy_with_buf(&mut decoder, &mut writer, &mut buf)?;
        io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;
    }

    file_reporter.finish();
    Ok(())
}

fn extract_tar_impl(
    tar_path: &Path,
    dest_dir: &Path,
    reporter: &ProgressReporter,
) -> Result<(), i32> {
    let file = open_file_shared_read(tar_path)?;
    let file_len = file.metadata().map_err(|_| PCL_ERR_IO)?.len();

    let file_reporter = ProgressReporter {
        cb: reporter.cb,
        user_data: reporter.user_data,
        total: file_len,
        last_percent: Mutex::new(0),
        done: AtomicU64::new(0),
    };

    if file_len == 0 {
        let _ = normalize_dest_root(dest_dir)?;
        file_reporter.finish();
        return Ok(());
    }

    let counting = CountingReader::new(BufReader::with_capacity(STREAM_READ_BUF_SIZE, file), &file_reporter);
    extract_tar_from_reader(counting, dest_dir)?;
    file_reporter.finish();
    Ok(())
}

fn extract_bzip2_impl(
    bz2_path: &Path,
    dest_dir: &Path,
    reporter: &ProgressReporter,
) -> Result<(), i32> {
    let file = open_file_shared_read(bz2_path)?;
    let file_len = file.metadata().map_err(|_| PCL_ERR_IO)?.len();
    if file_len == 0 {
        return Err(PCL_ERR_INVALID_FORMAT);
    }

    let file_reporter = ProgressReporter {
        cb: reporter.cb,
        user_data: reporter.user_data,
        total: file_len,
        last_percent: Mutex::new(0),
        done: AtomicU64::new(0),
    };

    let dest_root = normalize_dest_root(dest_dir)?;
    let output_path = single_output_path(bz2_path, &dest_root, ".bz2")?;
    if let Some(parent) = output_path.parent() {
        fs::create_dir_all(parent).map_err(|_| PCL_ERR_IO)?;
    }

    let counting = CountingReader::new(BufReader::with_capacity(STREAM_READ_BUF_SIZE, file), &file_reporter);
    let mut decoder = MultiBzDecoder::new(counting);
    let out = File::create(&output_path).map_err(|_| PCL_ERR_IO)?;
    let mut writer = BufWriter::with_capacity(COPY_BUF_SIZE, out);
    let mut buf = vec![0u8; COPY_BUF_SIZE];
    copy_with_buf(&mut decoder, &mut writer, &mut buf)?;
    io::Write::flush(&mut writer).map_err(|_| PCL_ERR_IO)?;

    file_reporter.finish();
    Ok(())
}

/// # Safety
/// `zip_path_ptr` and `dest_dir_ptr` must be valid UTF-16 slices of the specified lengths.
/// If `progress_cb` is `Some`, it must be safe to call synchronously from this function.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pcl_native_extract_zip(
    zip_path_ptr: *const u16,
    zip_path_len: usize,
    dest_dir_ptr: *const u16,
    dest_dir_len: usize,
    max_threads: u32,
    progress_cb: PclProgressCallback,
    user_data: *mut c_void,
) -> i32 {
    ffi_guard(|| {
        let zip_wide = match unsafe { slice_from_raw_parts_checked(zip_path_ptr, zip_path_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let dest_wide = match unsafe { slice_from_raw_parts_checked(dest_dir_ptr, dest_dir_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let zip_path = match utf16_to_path_buf(zip_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let dest_dir = match utf16_to_path_buf(dest_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let reporter = ProgressReporter::new(progress_cb, user_data, 0);
        match extract_zip_impl(&zip_path, &dest_dir, max_threads, &reporter) {
            Ok(()) => PCL_OK,
            Err(code) => code,
        }
    })
}

/// # Safety
/// `gz_path_ptr` and `dest_dir_ptr` must be valid UTF-16 slices of the specified lengths.
/// If `progress_cb` is `Some`, it must be safe to call synchronously from this function.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pcl_native_extract_gzip(
    gz_path_ptr: *const u16,
    gz_path_len: usize,
    dest_dir_ptr: *const u16,
    dest_dir_len: usize,
    progress_cb: PclProgressCallback,
    user_data: *mut c_void,
) -> i32 {
    ffi_guard(|| {
        let gz_wide = match unsafe { slice_from_raw_parts_checked(gz_path_ptr, gz_path_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let dest_wide = match unsafe { slice_from_raw_parts_checked(dest_dir_ptr, dest_dir_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let gz_path = match utf16_to_path_buf(gz_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let dest_dir = match utf16_to_path_buf(dest_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let reporter = ProgressReporter::new(progress_cb, user_data, 0);
        match extract_gzip_impl(&gz_path, &dest_dir, &reporter) {
            Ok(()) => PCL_OK,
            Err(code) => code,
        }
    })
}

/// # Safety
/// `tar_path_ptr` and `dest_dir_ptr` must be valid UTF-16 slices of the specified lengths.
/// If `progress_cb` is `Some`, it must be safe to call synchronously from this function.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pcl_native_extract_tar(
    tar_path_ptr: *const u16,
    tar_path_len: usize,
    dest_dir_ptr: *const u16,
    dest_dir_len: usize,
    progress_cb: PclProgressCallback,
    user_data: *mut c_void,
) -> i32 {
    ffi_guard(|| {
        let tar_wide = match unsafe { slice_from_raw_parts_checked(tar_path_ptr, tar_path_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let dest_wide = match unsafe { slice_from_raw_parts_checked(dest_dir_ptr, dest_dir_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let tar_path = match utf16_to_path_buf(tar_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let dest_dir = match utf16_to_path_buf(dest_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let reporter = ProgressReporter::new(progress_cb, user_data, 0);
        match extract_tar_impl(&tar_path, &dest_dir, &reporter) {
            Ok(()) => PCL_OK,
            Err(code) => code,
        }
    })
}

/// # Safety
/// `bz2_path_ptr` and `dest_dir_ptr` must be valid UTF-16 slices of the specified lengths.
/// If `progress_cb` is `Some`, it must be safe to call synchronously from this function.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn pcl_native_extract_bzip2(
    bz2_path_ptr: *const u16,
    bz2_path_len: usize,
    dest_dir_ptr: *const u16,
    dest_dir_len: usize,
    progress_cb: PclProgressCallback,
    user_data: *mut c_void,
) -> i32 {
    ffi_guard(|| {
        let bz2_wide = match unsafe { slice_from_raw_parts_checked(bz2_path_ptr, bz2_path_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let dest_wide = match unsafe { slice_from_raw_parts_checked(dest_dir_ptr, dest_dir_len) } {
            Ok(s) => s,
            Err(code) => return code,
        };
        let bz2_path = match utf16_to_path_buf(bz2_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let dest_dir = match utf16_to_path_buf(dest_wide) {
            Ok(p) => p,
            Err(code) => return code,
        };
        let reporter = ProgressReporter::new(progress_cb, user_data, 0);
        match extract_bzip2_impl(&bz2_path, &dest_dir, &reporter) {
            Ok(()) => PCL_OK,
            Err(code) => code,
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use bzip2::write::BzEncoder;
    use bzip2::Compression;
    use flate2::write::GzEncoder;
    use std::io::Write;
    use std::time::{SystemTime, UNIX_EPOCH};
    use zip::write::SimpleFileOptions;
    use zip::{CompressionMethod, ZipWriter};

    fn make_temp_dir(label: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join("artifacts")
            .join("test")
            .join("rust-archive")
            .join(format!("{label}-{}-{nanos}", std::process::id()));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    fn to_utf16(path: &Path) -> Vec<u16> {
        #[cfg(windows)]
        {
            use std::os::windows::ffi::OsStrExt;
            path.as_os_str().encode_wide().collect()
        }
        #[cfg(not(windows))]
        {
            path.to_str().unwrap().encode_utf16().collect()
        }
    }

    unsafe extern "C" fn record_progress(done: u64, total: u64, user_data: *mut c_void) {
        let events = unsafe { &mut *(user_data as *mut Vec<(u64, u64)>) };
        events.push((done, total));
    }

    fn crc32_ieee(data: &[u8]) -> u32 {
        let mut crc = 0xFFFF_FFFFu32;
        for &b in data {
            crc ^= b as u32;
            for _ in 0..8 {
                crc = if (crc & 1) != 0 {
                    (crc >> 1) ^ 0xEDB8_8320u32
                } else {
                    crc >> 1
                };
            }
        }
        !crc
    }

    fn write_raw_zip_with_gb18030_entry(path: &Path, raw_name: &[u8], content: &[u8]) {
        // 构造不含 UTF-8 flag (bit 11 = 0) 的 Stored 单条目 ZIP。
        let mut out = Vec::new();
        let crc = crc32_ieee(content);
        let len = content.len() as u32;
        let name_len = raw_name.len() as u16;

        // Local file header
        out.extend_from_slice(&0x0403_4b50u32.to_le_bytes());
        out.extend_from_slice(&20u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes()); // flags = 0 (no UTF-8)
        out.extend_from_slice(&0u16.to_le_bytes()); // stored
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&crc.to_le_bytes());
        out.extend_from_slice(&len.to_le_bytes());
        out.extend_from_slice(&len.to_le_bytes());
        out.extend_from_slice(&name_len.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(raw_name);
        out.extend_from_slice(content);

        let cd_offset = out.len() as u32;

        // Central directory header
        out.extend_from_slice(&0x0201_4b50u32.to_le_bytes());
        out.extend_from_slice(&20u16.to_le_bytes());
        out.extend_from_slice(&20u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&crc.to_le_bytes());
        out.extend_from_slice(&len.to_le_bytes());
        out.extend_from_slice(&len.to_le_bytes());
        out.extend_from_slice(&name_len.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(raw_name);

        let cd_size = (out.len() as u32) - cd_offset;

        // EOCD
        out.extend_from_slice(&0x0605_4b50u32.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());
        out.extend_from_slice(&1u16.to_le_bytes());
        out.extend_from_slice(&1u16.to_le_bytes());
        out.extend_from_slice(&cd_size.to_le_bytes());
        out.extend_from_slice(&cd_offset.to_le_bytes());
        out.extend_from_slice(&0u16.to_le_bytes());

        fs::write(path, out).unwrap();
    }

    #[test]
    fn extract_zip_parallel_with_empty_dirs_files_and_throttled_progress() {
        let root = make_temp_dir("zip-parallel");
        let zip_path = root.join("pack.zip");
        let dest = root.join("out");

        {
            let file = File::create(&zip_path).unwrap();
            let mut zw = ZipWriter::new(file);
            let opts = SimpleFileOptions::default().compression_method(CompressionMethod::Deflated);
            zw.add_directory("empty_dir/", opts).unwrap();
            zw.start_file("nested/empty.txt", opts).unwrap();
            for i in 0..250u32 {
                zw.start_file(format!("mods/sub_{}/item_{i:03}.txt", i % 5), opts)
                    .unwrap();
                let payload = format!("payload-{i}-").repeat(40);
                zw.write_all(payload.as_bytes()).unwrap();
            }
            zw.finish().unwrap();
        }

        let zip_u16 = to_utf16(&zip_path);
        let dest_u16 = to_utf16(&dest);
        let mut events: Vec<(u64, u64)> = Vec::new();
        let rc = unsafe {
            pcl_native_extract_zip(
                zip_u16.as_ptr(),
                zip_u16.len(),
                dest_u16.as_ptr(),
                dest_u16.len(),
                4,
                Some(record_progress),
                (&mut events as *mut Vec<(u64, u64)>).cast(),
            )
        };
        assert_eq!(rc, PCL_OK);
        assert!(dest.join("empty_dir").is_dir());
        assert_eq!(fs::read(dest.join("nested/empty.txt")).unwrap(), b"");
        assert_eq!(
            fs::read_to_string(dest.join("mods/sub_2/item_127.txt")).unwrap(),
            "payload-127-".repeat(40)
        );
        assert!(!events.is_empty() && events.len() <= 105);
        assert_eq!(events.last().copied(), Some((251, 251)));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn extract_zip_rejects_zip_slip_before_writing() {
        let root = make_temp_dir("zip-slip");
        let zip_path = root.join("evil.zip");
        let dest = root.join("out");

        write_raw_zip_with_gb18030_entry(&zip_path, b"../escaped.txt", b"boom");

        let zip_u16 = to_utf16(&zip_path);
        let dest_u16 = to_utf16(&dest);
        let rc = unsafe {
            pcl_native_extract_zip(
                zip_u16.as_ptr(),
                zip_u16.len(),
                dest_u16.as_ptr(),
                dest_u16.len(),
                0,
                None,
                std::ptr::null_mut(),
            )
        };
        assert_eq!(rc, PCL_ERR_INVALID_FORMAT);
        assert!(!root.join("escaped.txt").exists());

        let abs_zip = root.join("abs.zip");
        write_raw_zip_with_gb18030_entry(&abs_zip, b"C:/evil.txt", b"boom");
        let abs_u16 = to_utf16(&abs_zip);
        let rc2 = unsafe {
            pcl_native_extract_zip(
                abs_u16.as_ptr(),
                abs_u16.len(),
                dest_u16.as_ptr(),
                dest_u16.len(),
                0,
                None,
                std::ptr::null_mut(),
            )
        };
        assert_eq!(rc2, PCL_ERR_INVALID_FORMAT);

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn extract_zip_decodes_gb18030_chinese_filename() {
        let root = make_temp_dir("zip-gb18030");
        let zip_path = root.join("gbk.zip");
        let dest = root.join("out");

        let (raw_name, _, _) = GB18030.encode("整合包/中文配置.txt");
        write_raw_zip_with_gb18030_entry(&zip_path, raw_name.as_ref(), "你好世界".as_bytes());

        let zip_u16 = to_utf16(&zip_path);
        let dest_u16 = to_utf16(&dest);
        let rc = unsafe {
            pcl_native_extract_zip(
                zip_u16.as_ptr(),
                zip_u16.len(),
                dest_u16.as_ptr(),
                dest_u16.len(),
                0,
                None,
                std::ptr::null_mut(),
            )
        };
        assert_eq!(rc, PCL_OK);
        assert_eq!(
            fs::read_to_string(dest.join("整合包").join("中文配置.txt")).unwrap(),
            "你好世界"
        );

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn extract_gzip_tgz_tar_and_bzip2() {
        let root = make_temp_dir("streams");
        let dest_gz = root.join("gz");
        let dest_tgz = root.join("tgz");
        let dest_tar = root.join("tar");
        let dest_bz2 = root.join("bz2");

        // .gz single file
        let gz_path = root.join("sample.txt.gz");
        {
            let mut enc = GzEncoder::new(File::create(&gz_path).unwrap(), flate2::Compression::fast());
            enc.write_all(b"hello gzip world").unwrap();
            enc.finish().unwrap();
        }
        let gz_u16 = to_utf16(&gz_path);
        let dest_gz_u16 = to_utf16(&dest_gz);
        assert_eq!(
            unsafe {
                pcl_native_extract_gzip(
                    gz_u16.as_ptr(),
                    gz_u16.len(),
                    dest_gz_u16.as_ptr(),
                    dest_gz_u16.len(),
                    None,
                    std::ptr::null_mut(),
                )
            },
            PCL_OK
        );
        assert_eq!(
            fs::read_to_string(dest_gz.join("sample.txt")).unwrap(),
            "hello gzip world"
        );

        // .tar
        let tar_path = root.join("bundle.tar");
        {
            let mut builder = tar::Builder::new(File::create(&tar_path).unwrap());
            let data = b"tar payload 123";
            let mut header = tar::Header::new_gnu();
            header.set_size(data.len() as u64);
            header.set_mode(0o644);
            header.set_cksum();
            builder.append_data(&mut header, "dir/hello.txt", &data[..]).unwrap();
            builder.finish().unwrap();
        }
        let tar_u16 = to_utf16(&tar_path);
        let dest_tar_u16 = to_utf16(&dest_tar);
        assert_eq!(
            unsafe {
                pcl_native_extract_tar(
                    tar_u16.as_ptr(),
                    tar_u16.len(),
                    dest_tar_u16.as_ptr(),
                    dest_tar_u16.len(),
                    None,
                    std::ptr::null_mut(),
                )
            },
            PCL_OK
        );
        assert_eq!(
            fs::read_to_string(dest_tar.join("dir/hello.txt")).unwrap(),
            "tar payload 123"
        );

        // .tar.gz
        let tgz_path = root.join("bundle.tar.gz");
        {
            let enc = GzEncoder::new(File::create(&tgz_path).unwrap(), flate2::Compression::fast());
            let mut builder = tar::Builder::new(enc);
            let data = b"tgz payload abc";
            let mut header = tar::Header::new_gnu();
            header.set_size(data.len() as u64);
            header.set_mode(0o644);
            header.set_cksum();
            builder.append_data(&mut header, "sub/world.txt", &data[..]).unwrap();
            let enc = builder.into_inner().unwrap();
            enc.finish().unwrap();
        }
        let tgz_u16 = to_utf16(&tgz_path);
        let dest_tgz_u16 = to_utf16(&dest_tgz);
        let mut events: Vec<(u64, u64)> = Vec::new();
        assert_eq!(
            unsafe {
                pcl_native_extract_gzip(
                    tgz_u16.as_ptr(),
                    tgz_u16.len(),
                    dest_tgz_u16.as_ptr(),
                    dest_tgz_u16.len(),
                    Some(record_progress),
                    (&mut events as *mut Vec<(u64, u64)>).cast(),
                )
            },
            PCL_OK
        );
        assert_eq!(
            fs::read_to_string(dest_tgz.join("sub/world.txt")).unwrap(),
            "tgz payload abc"
        );
        assert!(!events.is_empty());

        // .bz2
        let bz2_path = root.join("data.bin.bz2");
        {
            let mut enc = BzEncoder::new(File::create(&bz2_path).unwrap(), Compression::fast());
            enc.write_all(b"hello bzip2 world").unwrap();
            enc.finish().unwrap();
        }
        let bz2_u16 = to_utf16(&bz2_path);
        let dest_bz2_u16 = to_utf16(&dest_bz2);
        assert_eq!(
            unsafe {
                pcl_native_extract_bzip2(
                    bz2_u16.as_ptr(),
                    bz2_u16.len(),
                    dest_bz2_u16.as_ptr(),
                    dest_bz2_u16.len(),
                    None,
                    std::ptr::null_mut(),
                )
            },
            PCL_OK
        );
        assert_eq!(
            fs::read_to_string(dest_bz2.join("data.bin")).unwrap(),
            "hello bzip2 world"
        );

        let _ = fs::remove_dir_all(&root);
    }
}
