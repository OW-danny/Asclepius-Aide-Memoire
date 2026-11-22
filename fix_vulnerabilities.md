# Fix NuGet Vulnerabilities
- [x] Reviewed supply-chain security
- [x] Inspect .csproj for PackageReference and vulnerable packages
- [ ] Fix vulnerable versions manually
- [ ] Upgrade to latest versions manually
- [ ] Verify build passes

## Package References
- Newtonsoft.Json: currently ??.?.??, latest 13.0.4
- System.Data.SqlClient: currently ??.?.??, latest 4.9.1 (deprecated, use Microsoft.Data.SqlClient)
- Other packages: list any others with known vulnerabilities or upgrade paths.