//! Preference storage is separate from the shipping build. Only serialized
//! bytes cross this boundary. Paths stay UTF-16, including unpaired surrogates.
use std::{
    ffi::OsString,
    fs::{self, OpenOptions},
    io::{self, ErrorKind, Read, Write},
    os::windows::{ffi::OsStringExt, fs::OpenOptionsExt},
    path::{Path, PathBuf},
};

const LIMIT: usize = 64 * 1024;
fn path(units: &[u16]) -> Option<PathBuf> {
    if units.is_empty() || units.contains(&0) {
        return None;
    }
    let path = PathBuf::from(OsString::from_wide(units));
    (path.is_absolute() && path.file_name().is_some()).then_some(path)
}

fn read(current: &Path, legacy: &Path, out: &mut [u8]) -> io::Result<usize> {
    // Match FileShare.Read | FileShare.Delete, allowing a concurrent replace.
    let target = if current.is_file() { current } else { legacy };
    let mut file = OpenOptions::new().read(true).share_mode(5).open(target)?;
    if !file.metadata()?.is_file() {
        return Err(ErrorKind::InvalidInput.into());
    }
    let mut total = 0;
    while total < out.len() {
        let n = file.read(&mut out[total..])?;
        if n == 0 {
            break;
        }
        total += n;
    }
    if total > LIMIT {
        return Err(ErrorKind::InvalidData.into());
    }
    Ok(total)
}

fn replace(current: &Path, temporary: &Path, data: &[u8]) -> io::Result<()> {
    let dir = current.parent().ok_or(ErrorKind::InvalidInput)?;
    if temporary.parent() != Some(dir)
        || temporary == current
        || data.is_empty()
        || data.len() > LIMIT
    {
        return Err(ErrorKind::InvalidInput.into());
    }
    fs::create_dir_all(dir)?;
    // Never truncate an existing path, including a temporary name collision.
    let mut file = OpenOptions::new()
        .write(true)
        .create_new(true)
        .share_mode(0)
        .open(temporary)?;
    let written = file.write_all(data);
    drop(file);
    let result = written.and_then(|_| fs::rename(temporary, current));
    if result.is_err() {
        let _ = fs::remove_file(temporary);
    }
    result
}

unsafe fn pinned_path(units: *const u16, len: i32) -> Option<PathBuf> {
    if units.is_null() || !(1..=32767).contains(&len) {
        return None;
    }
    // SAFETY: the host pins exactly len UTF-16 units for this call.
    path(unsafe { std::slice::from_raw_parts(units, len as usize) })
}

#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_load_settings(
    current: *const u16,
    n: i32,
    legacy: *const u16,
    m: i32,
    out: *mut u8,
    len: i32,
) -> i32 {
    if out.is_null() || len as usize != LIMIT + 1 {
        return -1;
    }
    // SAFETY: the caller pins two strings and a separate writable buffer,
    // with an extra byte so oversized inputs are rejected without truncation.
    unsafe {
        let (Some(a), Some(b)) = (pinned_path(current, n), pinned_path(legacy, m)) else {
            return -1;
        };
        read(&a, &b, std::slice::from_raw_parts_mut(out, len as usize))
            .map_or(-1, |size| size as i32)
    }
}
#[unsafe(no_mangle)]
unsafe extern "system" fn xeno_save_settings(
    current: *const u16,
    n: i32,
    temp: *const u16,
    m: i32,
    data: *const u8,
    len: i32,
) -> i32 {
    if data.is_null() || len <= 0 || len as usize > LIMIT {
        return 0;
    }
    // SAFETY: the host pins the strings and JSON until the write returns.
    unsafe {
        let (Some(a), Some(b)) = (pinned_path(current, n), pinned_path(temp, m)) else {
            return 0;
        };
        i32::from(replace(&a, &b, std::slice::from_raw_parts(data, len as usize)).is_ok())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn path_validation() {
        assert!(path(&[0]).is_none());
        assert!(path(&"relative.json".encode_utf16().collect::<Vec<_>>()).is_none());
        assert!(path(&"C:\\αβ\\settings.json".encode_utf16().collect::<Vec<_>>()).is_some());
    }
    #[test]
    fn atomic_replace_collision_and_byte_limit() -> io::Result<()> {
        let dir = std::env::temp_dir().join(format!(
            "xeno-pref-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        fs::create_dir(&dir)?;
        let current = dir.join("current.json");
        let legacy = dir.join("旧.json");
        let temp = dir.join("temp");
        let mut bytes = vec![0; LIMIT + 1];
        fs::write(&legacy, b"old")?;
        assert_eq!(read(&current, &legacy, &mut bytes)?, 3);
        assert!(replace(&current, &legacy, b"test").is_err());
        assert_eq!(fs::read(&legacy)?, b"old");
        replace(&current, &temp, b"one")?;
        replace(&current, &temp, &vec![1; LIMIT])?;
        assert_eq!(read(&current, &legacy, &mut bytes)?, LIMIT);
        assert!(!temp.exists());
        assert!(replace(&current, &temp, &bytes).is_err());
        assert_eq!(fs::read(&current)?.len(), LIMIT);
        fs::write(&current, &bytes)?;
        assert_eq!(
            read(&current, &legacy, &mut bytes).unwrap_err().kind(),
            ErrorKind::InvalidData
        );
        fs::remove_file(current)?;
        fs::remove_file(legacy)?;
        fs::remove_dir(dir)
    }
}
