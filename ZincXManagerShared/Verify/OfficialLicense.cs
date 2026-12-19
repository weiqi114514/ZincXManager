// System:DateTime / Guid / Environment 这些基础类型
using System;  // 基础类型 / 常用静态方法
// System.Collections.Generic:签发时组织 ProductFeatures 的字典
using System.Collections.Generic;  // 泛型集合
// System.IO:读 official.lic
using System.IO;  // 文件与目录读写
// System.Linq:把校验链结果转成列表
using System.Linq;  // LINQ 查询
// System.Security.Cryptography:SHA-256(pepper)
using System.Security.Cryptography;  // 加密与哈希
// System.Text:UTF-8 编解码
using System.Text;  // 文本编码与 StringBuilder
// Standard.Licensing:License 对象与签名/校验入口
using Standard.Licensing;  // 许可证对象与签名
// Standard.Licensing.Validation:ExpirationDate / Signature 校验链与失败类型
using Standard.Licensing.Validation;  // 许可证校验链

namespace ZincXManagerShared.Verify;

/// <summary>官方验证的结论(校验通过 / 哪一种不通过)。</summary>
public sealed class OfficialVerdict
{
    public bool Ok { get; init; }
    public string Code { get; init; } = "ok";
    public string Detail { get; init; } = "";
    public string Name { get; init; } = "";
    public string Serial { get; init; } = "";
    public DateTime Expires { get; init; }
    public byte[] Pepper { get; init; } = [];
    public string LicenseText { get; init; } = "";
}

/// <summary>ZXMOS 官方验证:ECDSA 签名的许可证(Standard.Licensing,XML),不绑机器码,只校验签名、有效期、product 字段。</summary>
public static class OfficialLicense
{
    public const string FileName = "official.lic";
    public const string Product = "ZXMOS";

    // 许可证 features 键:产品名。
    private const string FProduct = "product";
    // 许可证 features 键:序列号。
    private const string FSerial = "serial";
    // 许可证 features 键:签发日期。
    private const string FIssued = "issued";
    // 许可证 features 键:服务器名。
    private const string FName = "name";

    /// <summary>校验许可证:签名、有效期、product 字段。</summary>
    public static OfficialVerdict Verify(string licenseText, string publicKey)
        => VerifyCore(licenseText, publicKey);

    private static OfficialVerdict VerifyCore(string licenseText, string publicKey)
    {
        if (string.IsNullOrWhiteSpace(licenseText))
        {
            return new OfficialVerdict { Ok = false, Code = "bad-format", Detail = "许可证是空的" };
        }

        if (string.IsNullOrWhiteSpace(publicKey))
        {
            return new OfficialVerdict { Ok = false, Code = "no-key", Detail = "内置公钥读取失败" };
        }

        License lic;
        try
        {
            lic = License.Load(licenseText);
        }
        catch (Exception ex)
        {
            return new OfficialVerdict { Ok = false, Code = "bad-format", Detail = "许可证解析失败:" + ex.Message };
        }

        IReadOnlyList<IValidationFailure> failures;
        try
        {
            failures = lic.Validate()
                .ExpirationDate(DateTime.Now)
                .And()
                .Signature(publicKey)
                .AssertValidLicense()
                .ToList();
        }
        catch (Exception ex)
        {
            return new OfficialVerdict { Ok = false, Code = "bad-format", Detail = "许可证校验失败:" + ex.Message };
        }

        if (failures.Count > 0)
        {
            foreach (var failure in failures)
            {
                if (failure is LicenseExpiredValidationFailure)
                {
                    return new OfficialVerdict
                    {
                        Ok = false,
                        Code = "expired",
                        Detail = "许可证已于 " + lic.Expiration.ToString("yyyy-MM-dd") + " 到期",
                        Name = Field(lic, FName),
                        Serial = Field(lic, FSerial),
                        Expires = lic.Expiration,
                    };
                }
            }

            return new OfficialVerdict
            {
                Ok = false,
                Code = "bad-signature",
                Detail = "签名对不上(许可证被改过,或者不是官方签发的)",
            };
        }

        var product = Field(lic, FProduct);
        var serial = Field(lic, FSerial);
        var name = Field(lic, FName);

        if (product.Length == 0)
        {
            return new OfficialVerdict { Ok = false, Code = "bad-format", Detail = "许可证缺字段(product 必须有)" };
        }

        if (!string.Equals(product, Product, StringComparison.OrdinalIgnoreCase))
        {
            return new OfficialVerdict { Ok = false, Code = "bad-format", Detail = "许可证是给 " + product + " 的,不是 " + Product };
        }

        return new OfficialVerdict
        {
            Ok = true,
            Code = "ok",
            Detail = "许可证有效",
            Name = name,
            Serial = serial,
            Expires = lic.Expiration,
            Pepper = PepperOf(licenseText),
            LicenseText = licenseText,
        };
    }

    /// <summary>取许可证 features 里的一个字段,没有就返回空串。</summary>
    private static string Field(License lic, string name)
        => lic.ProductFeatures?.Get(name)?.Trim() ?? "";

    /// <summary>默认读工作目录下的 official.lic（可用 ZXM_LICENSE 覆盖）。</summary>
    public static OfficialVerdict Check(string? directory = null)
    {
        var dir = directory ?? Directory.GetCurrentDirectory();

        var licensePath = Environment.GetEnvironmentVariable("ZXM_LICENSE");
        if (string.IsNullOrWhiteSpace(licensePath))
        {
            licensePath = Path.Combine(dir, FileName);
        }

        try
        {
            if (!File.Exists(licensePath))
            {
                return new OfficialVerdict
                {
                    Ok = false,
                    Code = "no-file",
                    Detail = "没找到许可证 " + licensePath + "(把官方签发的 " + FileName + " 放到 exe 同目录)",
                };
            }

            var text = File.ReadAllText(licensePath, Encoding.UTF8);
            return Verify(text, OfficialKey.Create());
        }
        catch (Exception ex)
        {
            return new OfficialVerdict { Ok = false, Code = "bad-format", Detail = "读许可证失败:" + ex.Message };
        }
    }

    /// <summary>签发一张许可证(给 zxm-lic 用):写入名称、序列号、天数(0 = 100 年)。</summary>
    public static string Sign(string privateKey, string passphrase, string name, int days, string serial)
    {
        var now = DateTime.Now;
        var expires = days <= 0 ? now.AddYears(100) : now.AddDays(days);

        var license = License.New()
            .WithUniqueIdentifier(Guid.NewGuid())
            .As(LicenseType.Standard)
            .ExpiresAt(expires)
            .WithProductFeatures(new Dictionary<string, string>
            {
                [FProduct] = Product,
                [FSerial] = serial,
                [FIssued] = now.ToString("yyyy-MM-dd"),
                [FName] = name,
            })
            .CreateAndSignWithPrivateKey(privateKey, passphrase);

        return license.ToString();
    }

    /// <summary>由许可证原文算 pepper(第二层校验用)。</summary>
    private static byte[] PepperOf(string licenseText)
        => SHA256.HashData(Encoding.UTF8.GetBytes(licenseText));
}
