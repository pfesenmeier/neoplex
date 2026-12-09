public struct NvimVersion: Sendable, Comparable, CustomStringConvertible {
    public var major: Int
    public var minor: Int
    public var patch: Int
    public var prerelease: Bool

    /// The oldest nvim this client supports (open question 1). Nightly builds
    /// of this version (`0.13.0-dev`) count as supported.
    public static let minimum = NvimVersion(major: 0, minor: 13, patch: 0)

    public init(major: Int, minor: Int, patch: Int, prerelease: Bool = false) {
        self.major = major
        self.minor = minor
        self.patch = patch
        self.prerelease = prerelease
    }

    /// Reads the version out of a `nvim_get_api_info()` result.
    public init?(apiInfo: MsgPackValue) {
        guard let v = apiInfo[1]?["version"], let major = v["major"]?.intValue,
              let minor = v["minor"]?.intValue, let patch = v["patch"]?.intValue
        else { return nil }
        self.init(major: major, minor: minor, patch: patch, prerelease: v["prerelease"]?.boolValue ?? false)
    }

    public static func < (a: NvimVersion, b: NvimVersion) -> Bool {
        (a.major, a.minor, a.patch) < (b.major, b.minor, b.patch)
    }

    public var description: String { "\(major).\(minor).\(patch)\(prerelease ? "-dev" : "")" }
}
