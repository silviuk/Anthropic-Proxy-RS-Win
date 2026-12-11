use crate::cli::Cli;
use anyhow::{bail, Context, Result};
use std::{
    fs::{self, File, OpenOptions},
    io::Write,
    os::windows::{
        ffi::OsStringExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
        process::CommandExt,
    },
    path::{Path, PathBuf},
    process::Stdio,
    time::Duration,
};
use windows_sys::Win32::{
    Foundation::{CloseHandle, FILETIME, HANDLE, WAIT_OBJECT_0, WAIT_TIMEOUT},
    System::Threading::{
        CreateEventW, GetProcessTimes, OpenEventW, OpenProcess, QueryFullProcessImageNameW,
        SetEvent, TerminateProcess, WaitForSingleObject, CREATE_NEW_PROCESS_GROUP,
        CREATE_NO_WINDOW, EVENT_MODIFY_STATE, PROCESS_QUERY_LIMITED_INFORMATION,
        PROCESS_SYNCHRONIZE, PROCESS_TERMINATE,
    },
};

struct Process(HANDLE);
impl Drop for Process {
    fn drop(&mut self) {
        unsafe { CloseHandle(self.0) };
    }
}

fn process(pid: u32, terminate: bool) -> Result<Option<Process>> {
    let access = PROCESS_QUERY_LIMITED_INFORMATION
        | PROCESS_SYNCHRONIZE
        | if terminate { PROCESS_TERMINATE } else { 0 };
    let handle = unsafe { OpenProcess(access, 0, pid) };
    if handle.is_null() {
        let error = std::io::Error::last_os_error();
        // ERROR_INVALID_PARAMETER means the process no longer exists.
        if error.raw_os_error() == Some(87) {
            return Ok(None);
        }
        return Err(error.into());
    }
    Ok(Some(Process(handle)))
}

fn running(process: &Process) -> Result<bool> {
    match unsafe { WaitForSingleObject(process.0, 0) } {
        WAIT_TIMEOUT => Ok(true),
        WAIT_OBJECT_0 => Ok(false),
        _ => Err(std::io::Error::last_os_error().into()),
    }
}

#[derive(Clone, Copy)]
struct Identity {
    pid: u32,
    created: Option<u64>,
}

fn read_identity(path: &Path) -> Result<Identity> {
    let value = fs::read_to_string(path)
        .with_context(|| format!("Cannot read PID file: {}", path.display()))?;
    let mut fields = value.split_ascii_whitespace();
    let pid = fields
        .next()
        .context("Missing PID")?
        .parse::<u32>()
        .context("Invalid PID")?;
    let created = fields
        .next()
        .map(str::parse)
        .transpose()
        .context("Invalid process creation time")?;
    anyhow::ensure!(
        pid > 0 && fields.next().is_none(),
        "Invalid proxy process record"
    );
    Ok(Identity { pid, created })
}

fn creation_time(process: &Process) -> Result<u64> {
    let zero = FILETIME {
        dwLowDateTime: 0,
        dwHighDateTime: 0,
    };
    let (mut created, mut exit, mut kernel, mut user) = (zero, zero, zero, zero);
    if unsafe { GetProcessTimes(process.0, &mut created, &mut exit, &mut kernel, &mut user) } == 0 {
        return Err(std::io::Error::last_os_error().into());
    }
    Ok((u64::from(created.dwHighDateTime) << 32) | u64::from(created.dwLowDateTime))
}

fn is_proxy_image(process: &Process) -> Result<bool> {
    let mut name = vec![0u16; 32768];
    let mut length = name.len() as u32;
    if unsafe { QueryFullProcessImageNameW(process.0, 0, name.as_mut_ptr(), &mut length) } == 0 {
        return Err(std::io::Error::last_os_error().into());
    }
    let image = PathBuf::from(std::ffi::OsString::from_wide(&name[..length as usize]));
    let expected = std::env::current_exe()?;
    // Canonicalization removes long-path prefixes and resolves aliases like symlinks.
    let image = image.canonicalize()?;
    let expected = expected.canonicalize()?;
    Ok(image == expected
        || image
            .to_string_lossy()
            .eq_ignore_ascii_case(&expected.to_string_lossy()))
}

fn owned_process(identity: Identity, terminate: bool) -> Result<Option<Process>> {
    let Some(handle) = process(identity.pid, terminate)? else {
        return Ok(None);
    };
    if !running(&handle)? || !is_proxy_image(&handle)? {
        return Ok(None);
    }
    let Some(created) = identity.created else {
        bail!("The running proxy was started by an older build. Stop it with that build before starting or stopping a new instance.");
    };
    if creation_time(&handle)? != created {
        return Ok(None);
    }
    Ok(Some(handle))
}

fn lock(path: &Path, suffix: &str) -> Result<File> {
    let mut name = path.as_os_str().to_os_string();
    name.push(suffix);
    let lock = OpenOptions::new()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(name)?;
    lock.lock()?;
    Ok(lock)
}

fn remove_stale(path: &Path) -> Result<()> {
    if path.try_exists()? {
        anyhow::ensure!(
            owned_process(read_identity(path)?, false)?.is_none(),
            "A proxy is already running for this PID file"
        );
        fs::remove_file(path)?;
    }
    Ok(())
}

pub struct ShutdownEvent(OwnedHandle);

impl ShutdownEvent {
    pub async fn wait(&self) {
        while unsafe { WaitForSingleObject(self.0.as_raw_handle(), 0) } == WAIT_TIMEOUT {
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
    }
}

fn shutdown_event_name(identity: Identity) -> Vec<u16> {
    format!(
        r"Local\AnthropicProxyShutdown-{}-{}",
        identity.pid,
        identity.created.unwrap_or(0)
    )
    .encode_utf16()
    .chain(Some(0))
    .collect()
}

pub fn register_worker(path: &Path) -> Result<ShutdownEvent> {
    let pid = std::process::id();
    let handle = process(pid, false)?.context("Could not identify the proxy worker")?;
    let created = creation_time(&handle)?;
    let identity = Identity {
        pid,
        created: Some(created),
    };
    let name = shutdown_event_name(identity);
    let event = unsafe { CreateEventW(std::ptr::null(), 1, 0, name.as_ptr()) };
    if event.is_null() {
        return Err(std::io::Error::last_os_error().into());
    }
    let event = ShutdownEvent(unsafe { OwnedHandle::from_raw_handle(event) });
    let _claim = lock(path, ".claim.lock")?;
    remove_stale(path)?;
    let mut name = path.as_os_str().to_os_string();
    name.push(format!(".{pid}.{created}.tmp"));
    let temporary = PathBuf::from(name);
    let result = (|| -> Result<()> {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        writeln!(file, "{pid} {created}")?;
        drop(file);
        fs::rename(&temporary, path)?;
        Ok(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    result?;
    Ok(event)
}

pub fn start(cli: &Cli) -> Result<bool> {
    let _operation = lock(&cli.pid_file, ".operation.lock")?;
    {
        let _claim = lock(&cli.pid_file, ".claim.lock")?;
        remove_stale(&cli.pid_file)?;
    }
    let log_path = cli
        .log_file
        .clone()
        .unwrap_or_else(|| std::env::temp_dir().join("anthropic-proxy.log"));
    let log = fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(&log_path)?;
    let args = std::env::args_os().skip(1).filter(|arg| arg != "--daemon");
    let mut child = std::process::Command::new(std::env::current_exe()?)
        .args(args)
        .arg("--daemon-child")
        .stdin(Stdio::null())
        .stdout(log.try_clone()?)
        .stderr(log)
        .creation_flags(CREATE_NO_WINDOW | CREATE_NEW_PROCESS_GROUP)
        .spawn()?;
    // The child writes its PID only after configuration and listener setup succeed.
    for _ in 0..200 {
        if let Some(status) = child.try_wait()? {
            bail!("Daemon exited with {status}; see {}", log_path.display());
        }
        if read_identity(&cli.pid_file)
            .ok()
            .is_some_and(|identity| identity.pid == child.id() && identity.created.is_some())
        {
            eprintln!(
                "Daemon started (PID: {}); log: {}",
                child.id(),
                log_path.display()
            );
            return Ok(true);
        }
        std::thread::sleep(Duration::from_millis(50));
    }
    child.kill()?;
    child.wait()?;
    let _claim = lock(&cli.pid_file, ".claim.lock")?;
    if read_identity(&cli.pid_file)
        .ok()
        .is_some_and(|identity| identity.pid == child.id())
    {
        let _ = fs::remove_file(&cli.pid_file);
    }
    bail!("Daemon did not become ready; see {}", log_path.display())
}

pub fn check_status(path: &Path) -> Result<()> {
    let _claim = lock(path, ".claim.lock")?;
    let identity = read_identity(path)?;
    if owned_process(identity, false)?.is_some() {
        eprintln!("Daemon is running (PID: {})", identity.pid);
        return Ok(());
    }
    bail!("Daemon is not running; stale PID file: {}", path.display())
}

pub fn stop_daemon(path: &Path) -> Result<()> {
    let _operation = lock(path, ".operation.lock")?;
    let _claim = lock(path, ".claim.lock")?;
    let identity = read_identity(path)?;
    if let Some(handle) = owned_process(identity, true)? {
        let name = shutdown_event_name(identity);
        let event = unsafe { OpenEventW(EVENT_MODIFY_STATE, 0, name.as_ptr()) };
        let stopped = if event.is_null() {
            false
        } else {
            let event = Process(event);
            unsafe {
                SetEvent(event.0) != 0 && WaitForSingleObject(handle.0, 3000) == WAIT_OBJECT_0
            }
        };
        if !stopped && running(&handle)? {
            if unsafe { TerminateProcess(handle.0, 0) } == 0 && running(&handle)? {
                return Err(std::io::Error::last_os_error().into());
            }
            anyhow::ensure!(
                unsafe { WaitForSingleObject(handle.0, 5000) } == WAIT_OBJECT_0,
                "Timed out waiting for daemon to stop"
            );
        }
    }
    fs::remove_file(path)?;
    eprintln!("Daemon stopped (PID: {})", identity.pid);
    Ok(())
}
